using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using ShotMark.Core;
using SkiaSharp;

namespace ShotMark.Services
{
    /// <summary>
    /// The part of <see cref="SmokeTest"/> about files: saving when something is in the way, damaged settings,
    /// the library and its text index, photos with EXIF orientation, very long PDF pages.
    /// </summary>
    internal static class SmokeTestCore
    {
        public static async Task RunAsync(string dir, Action<bool, string> expect)
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(dir);

            Settings(expect);
            Orientation(expect);
            LongPdf(dir, expect);
            Temporary(dir, expect);
            Hidden(expect);

            string library = AppSettings.Current.LibraryFolder;
            try
            {
                AppSettings.Current.LibraryFolder = Path.Combine(dir, "biblioteca"); // in memory only, never saved
                Directory.CreateDirectory(Library.Folder);
                await BlockedSave(expect);
                Leftovers(expect);
                Index(expect);
                Search(expect);
            }
            finally
            {
                LibraryIndex.Flush();
                AppSettings.Current.LibraryFolder = library;
            }
        }

        private static CaptureDocument NewDocument(byte gray = 200)
        {
            var pixels = new byte[80 * 40 * 4];
            Array.Fill(pixels, gray);
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return new CaptureDocument(ImageUtil.FromBgra(pixels, 80, 40));
        }

        private static void Settings(Action<bool, string> expect)
        {
            var s = AppSettings.Parse("""{ "RecordFps": 12, "IncludeCursor": true, "JpegQuality": "oitenta", "RegionHotkey": null, "DoFuturo": {"a":[1]}, "ExportFormat": "jpg", }""", out var problems);
            expect(s.RecordFps == 12 && s.IncludeCursor && s.ExportFormat == "jpg", "Configurações: as opções válidas deveriam ser mantidas");
            expect(s.JpegQuality == new AppSettings().JpegQuality && s.RegionHotkey != null, "Configurações: as inválidas deveriam voltar ao padrão");
            expect(problems.Count == 2, "Configurações: problemas informados: " + string.Join("; ", problems));

            s = AppSettings.Parse("""{ "RecordFps": 12, "ExportFormat": "jp""", out problems);
            expect(s.RecordFps == 12 && s.ExportFormat == "png" && problems.Count > 0, "Configurações: arquivo cortado ao meio");
            AppSettings.Parse("", out problems);
            expect(problems.Count > 0, "Configurações: arquivo vazio");
            AppSettings.Parse("""{ "LastRegion": null, "SkippedUpdateVersion": null }""", out problems);
            expect(problems.Count == 0, "Configurações: null é válido nas opções que o aceitam");

            // Win+Shift+S: on by default, except for who had already given it to another action.
            expect(AppSettings.Parse("{ \"RecordFps\": 12 }", out _).UseWinShiftS, "Configurações: Win+Shift+S deveria vir ligado");
            const string ocrOnWinShiftS = "\"OcrHotkey\": { \"Modifiers\": 12, \"Key\": 83 }";
            expect(!AppSettings.Parse("{ " + ocrOnWinShiftS + " }", out _).UseWinShiftS, "Configurações: o Win+Shift+S escolhido para outra ação deveria ser mantido");
            expect(AppSettings.Parse("{ \"UseWinShiftS\": true, " + ocrOnWinShiftS + " }", out _).UseWinShiftS, "Configurações: a opção gravada deveria valer");

            // A file that could only be read later: what changed in this session wins.
            var session = new AppSettings { RecordFps = 30 };
            session.MergeFrom(new AppSettings { RecordFps = 5, JpegQuality = 50 }, new AppSettings());
            expect(session.RecordFps == 30 && session.JpegQuality == 50, "Configurações: juntar com o arquivo lido depois");
        }

        private static void Orientation(Action<bool, string> expect)
        {
            const int w = 64, h = 32;
            // Corners as stored (TL, TR, BL, BR), and where they must show up for each EXIF orientation.
            var colors = new Dictionary<char, SKColor> { ['R'] = SKColors.Red, ['G'] = SKColors.Lime, ['B'] = SKColors.Blue, ['W'] = SKColors.White };
            string[] shown = { "RGBW", "GRWB", "WBGR", "BWRG", "RBGW", "BRWG", "WGBR", "GWRB" };
            using var bitmap = new SKBitmap(w, h);
            using (var canvas = new SKCanvas(bitmap))
            {
                for (int i = 0; i < 4; i++)
                {
                    using var paint = new SKPaint { Color = colors["RGBW"[i]] };
                    canvas.DrawRect(i % 2 * w / 2, i / 2 * h / 2, w / 2, h / 2, paint);
                }
            }
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Jpeg, 95);
            byte[] jpeg = encoded.ToArray();

            for (int o = 1; o <= 8; o++)
            {
                using var file = new MemoryStream();
                file.Write(jpeg, 0, 2);
                file.Write(new byte[] { 0xFF, 0xE1, 0, 34 });
                file.Write(Encoding.ASCII.GetBytes("Exif\0\0II*\0"));
                file.Write(new byte[] { 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, (byte)o, 0, 0, 0, 0, 0, 0, 0 });
                file.Write(jpeg, 2, jpeg.Length - 2);
                file.Position = 0;

                using var image = ImageUtil.Decode(file);
                var size = image.PixelSize;
                expect(size == (o >= 5 ? new PixelSize(h, w) : new PixelSize(w, h)), $"EXIF {o}: tamanho {size}");
                byte[] px = ImageUtil.ToBgra(image);
                string found = "";
                for (int i = 0; i < 4; i++)
                {
                    int p = ((i / 2 * 2 + 1) * size.Height / 4 * size.Width + (i % 2 * 2 + 1) * size.Width / 4) * 4;
                    found += colors.First(c => Math.Abs(c.Value.Blue - px[p]) < 60 && Math.Abs(c.Value.Green - px[p + 1]) < 60 && Math.Abs(c.Value.Red - px[p + 2]) < 60).Key;
                }
                expect(found == shown[o - 1], $"EXIF {o}: cantos {found}, esperado {shown[o - 1]}");
            }
        }

        private static void LongPdf(string dir, Action<bool, string> expect)
        {
            string file = Path.Combine(dir, "longo.pdf");
            using (var tall = ImageUtil.FromBgra(new byte[20 * 24000 * 4], 20, 24000)) PdfWriter.WriteImage(tall, file);
            string pdf = Encoding.Latin1.GetString(File.ReadAllBytes(file));
            expect(pdf.Contains("/MediaBox [0 0 12 14400]"), "PDF: a página deveria ter no máximo 14400 pt");
        }

        private static void Temporary(string dir, Action<bool, string> expect)
        {
            if (OperatingSystem.IsLinux())
                expect((File.GetUnixFileMode(TempFolder.Root) & (UnixFileMode)0b111_111) == 0, "Pasta temporária: outros usuários têm acesso");

            string old = Path.Combine(dir, "temp");
            Directory.CreateDirectory(Path.Combine(old, "sub"));
            File.WriteAllText(Path.Combine(old, "novo.png"), "");
            foreach (string name in new[] { "velho.png", "sub/velho.png" })
            {
                File.WriteAllText(Path.Combine(old, name), "");
                File.SetLastWriteTimeUtc(Path.Combine(old, name), DateTime.UtcNow.AddDays(-5));
            }
            TempFolder.DeleteOldIn(old, TimeSpan.FromDays(3));
            expect(Directory.GetFiles(old, "*", SearchOption.AllDirectories).Length == 1, "Pasta temporária: só os arquivos velhos deveriam sair");
        }

        private static void Hidden(Action<bool, string> expect)
        {
            var doc = NewDocument();
            doc.Annotations.Add(new ArrowAnnotation { X1 = 5, Y1 = 5, X2 = 30, Y2 = 30 });
            expect(Redaction.Key(doc.Annotations).Length == 0 && ReferenceEquals(Redaction.VisibleImage(doc.Image, doc.Annotations), doc.Image),
                "Texto oculto: uma seta não esconde nada");

            var pixels = ImageUtil.ToBgra(doc.Image);
            for (int x = 40; x < 80; x += 2) pixels[(20 * 80 + x) * 4] = 0; // the "text"
            var image = ImageUtil.FromBgra(pixels, 80, 40);
            var cover = new PixelateAnnotation { X1 = 40, Y1 = 0, X2 = 80, Y2 = 40, BlockSize = 12 };
            string hidden = Redaction.Key(new Annotation[] { cover });
            var visible = ImageUtil.ToBgra(Redaction.VisibleImage(image, new Annotation[] { cover }));
            expect(hidden.Length > 0 && visible[(20 * 80 + 60) * 4] > 60, "Texto oculto: a área pixelada não deveria ser lida do original");
            cover.X1 = 50;
            expect(Redaction.Key(new Annotation[] { cover }) != hidden, "Texto oculto: mover a área deveria pedir nova leitura");
        }

        private static async Task BlockedSave(Action<bool, string> expect)
        {
            // A folder with the name of the file: as impossible to replace as a file held by another program.
            string path = Path.Combine(Library.Folder, "bloqueado.smk");
            Directory.CreateDirectory(Path.Combine(path, "x"));
            var doc = NewDocument();
            string? copy = null;
            try { await DocumentStore.SaveAsync(doc, path); }
            catch (SavedToCopyException ex) { copy = ex.CopyPath; }
            expect(copy != null && DocumentStore.Load(copy).Image.PixelSize == doc.Image.PixelSize, "Salvar com o arquivo bloqueado: deveria guardar uma cópia");
            expect(!File.Exists(path + ".tmp"), "Salvar com o arquivo bloqueado: sobrou o .tmp");

            Directory.Delete(path, recursive: true);
            await DocumentStore.SaveAsync(doc, path);
            expect(File.Exists(path) && !File.Exists(copy), "Salvar depois do bloqueio: a cópia deveria sair");

            // Saved in another place instead: the copy is of no use any more.
            File.Delete(path);
            Directory.CreateDirectory(Path.Combine(path, "x"));
            try { await DocumentStore.SaveAsync(doc, path); }
            catch (SavedToCopyException ex) { copy = ex.CopyPath; }
            expect(File.Exists(copy), "Salvar com o arquivo bloqueado de novo: deveria guardar uma cópia");
            DocumentStore.ForgetCopy(path);
            DocumentStore.FlushPending();
            expect(!File.Exists(copy), "Salvar em outro lugar: a cópia deveria sair");
            // "Manter só a cópia": a later save of the file must not take those edits away.
            try { await DocumentStore.SaveAsync(doc, path); }
            catch (SavedToCopyException ex) { copy = ex.CopyPath; }
            DocumentStore.KeepCopy(path);
            Directory.Delete(path, recursive: true);
            await DocumentStore.SaveAsync(doc, path);
            expect(File.Exists(copy), "Manter só a cópia: a cópia saiu");
            File.Delete(copy!);

            // The user worked on the copy meanwhile: the next edits go to another one.
            File.Delete(path);
            Directory.CreateDirectory(Path.Combine(path, "x"));
            try { await DocumentStore.SaveAsync(doc, path); }
            catch (SavedToCopyException ex) { copy = ex.CopyPath; }
            File.SetLastWriteTimeUtc(copy!, DateTime.UtcNow.AddMinutes(1));
            string? second = null;
            try { await DocumentStore.SaveAsync(doc, path); }
            catch (SavedToCopyException ex) { second = ex.CopyPath; }
            expect(second != null && second != copy, "Salvar com o arquivo bloqueado: a cópia em que o usuário mexeu foi substituída");
            Directory.Delete(path, recursive: true);
            await DocumentStore.SaveAsync(doc, path);
            expect(File.Exists(copy) && !File.Exists(second), "Salvar depois do bloqueio: a cópia em que o usuário mexeu deveria ficar");
            File.Delete(copy!);

            if (OperatingSystem.IsWindows())
            {
                // The real thing: another program is reading the file and does not let it be replaced.
                string? held = null;
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    try { await DocumentStore.SaveAsync(doc, path); }
                    catch (SavedToCopyException ex) { held = ex.CopyPath; }
                }
                expect(held != null && File.Exists(held), "Salvar com o arquivo aberto por outro programa: deveria guardar uma cópia");
                Task again;
                using (SafeFile.OpenShared(path))
                {
                    again = DocumentStore.SaveAsync(doc, path);
                    await Task.Delay(400);
                }
                await again;
                expect(!File.Exists(held), "Salvar com o arquivo sendo lido por um instante: deveria funcionar");
            }

            // A capture that could not be written yet keeps its name: the next one would be replaced by its retry.
            string pattern = AppSettings.Current.FileNamePattern;
            AppSettings.Current.FileNamePattern = "sem hora";
            string wanted = Library.NewPath();
            Directory.CreateDirectory(wanted + ".tmp");
            bool refused = false;
            try { await DocumentStore.SaveAsync(NewDocument(), wanted); }
            catch (Exception) { refused = true; }
            expect(refused && Library.NewPath() != wanted, "Nome da captura: o de uma captura ainda não gravada foi dado a outra");
            Directory.Delete(wanted + ".tmp");
            await DocumentStore.SaveAsync(NewDocument(), wanted);
            File.Delete(wanted);
            expect(Library.NewPath() == wanted, "Nome da captura: continuou reservado depois de gravada");
            AppSettings.Current.FileNamePattern = pattern;

            // Freed after a moment: no copy at all.
            File.Delete(path);
            Directory.CreateDirectory(Path.Combine(path, "x"));
            var saving = DocumentStore.SaveAsync(doc, path);
            await Task.Delay(250);
            Directory.Delete(path, recursive: true);
            await saving;
            expect(Directory.GetFiles(Library.Folder).Length == 1, "Salvar com bloqueio breve: deveria tentar de novo");
        }

        private static void Leftovers(Action<bool, string> expect)
        {
            string whole = Path.Combine(Library.Folder, "interrompido.smk"), cut = Path.Combine(Library.Folder, "cortado.smk");
            DocumentStore.Save(NewDocument(), whole);
            byte[] data = File.ReadAllBytes(whole);
            File.Move(whole, whole + ".tmp");
            File.WriteAllBytes(cut + ".tmp", data.AsSpan(0, data.Length / 2).ToArray());
            foreach (string name in new[] { whole, cut }) File.SetLastWriteTimeUtc(name + ".tmp", DateTime.UtcNow.AddMinutes(-10));

            var recovered = Library.RecoverLeftovers();
            bool back = recovered.Count == 1 && recovered[0] == whole && File.Exists(whole);
            string found = back ? "" : $" (voltaram: {string.Join(", ", recovered)}; na pasta: " +
                string.Join(", ", new DirectoryInfo(Library.Folder).GetFiles().Select(f => $"{f.Name} {f.Length} bytes {f.LastWriteTimeUtc:HH:mm:ss}")) +
                $"; agora {DateTime.UtcNow:HH:mm:ss}; pendente: {DocumentStore.IsPending(whole)})";
            expect(back, "Recuperar: o arquivo completo deveria voltar à biblioteca" + found);
            expect(Directory.GetFiles(Library.Folder, "*.tmp").Length == 0, "Recuperar: sobrou .tmp");
        }

        private static void Index(Action<bool, string> expect)
        {
            string open = Path.Combine(Library.Folder, "aberto.smk"), hidden = Path.Combine(Library.Folder, "oculto.smk");
            DocumentStore.Save(NewDocument(), open);
            var doc = NewDocument();
            doc.Annotations.Add(new BlurAnnotation { X1 = 0, Y1 = 0, X2 = 40, Y2 = 40 });
            DocumentStore.Save(doc, hidden);

            LibraryIndex.Set(open, "nota fiscal");
            LibraryIndex.Set(hidden, "senha secreta");
            string cropped = Path.Combine(Library.Folder, "recortado.smk");
            DocumentStore.Save(new CaptureDocument(doc.Image) { CreatedUtc = DateTime.UtcNow.AddMinutes(-5) }, cropped); // saved again long after
            LibraryIndex.Set(cropped, "outra secreta");
            LibraryIndex.Version = 1;
            TextIndexer.Upgrade();
            expect(!LibraryIndex.Has(cropped), "Índice: o texto de uma captura alterada depois deveria ser lido de novo");
            File.Delete(cropped);
            expect(LibraryIndex.Get(open) == "nota fiscal" && !LibraryIndex.Has(hidden), "Índice: só o texto de capturas com algo oculto deveria sair");
            string json = File.ReadAllText(Path.Combine(Library.Folder, "index.json"));
            expect(!json.Contains("secreta") && LibraryIndex.Version == LibraryIndex.CurrentVersion, "Índice: o texto oculto continuou no arquivo");
        }

        private static void Search(Action<bool, string> expect)
        {
            byte[] file = File.ReadAllBytes(Path.Combine(Library.Folder, "aberto.smk"));
            int before = Library.Scan().Count;
            for (int i = 0; i < 900; i++) File.WriteAllBytes(Path.Combine(Library.Folder, $"cap-{i:0000}.smk"), file);
            LibraryIndex.Set(Path.Combine(Library.Folder, "cap-0007.smk"), "Relatório de Março");

            var clock = System.Diagnostics.Stopwatch.StartNew();
            var all = Library.Scan().Select(f => new LibraryItem(f.Path, f.Modified)).ToList();
            expect(all.Count == before + 900, $"Biblioteca: {all.Count} capturas, esperado {before + 900}");
            var found = all.Where(i => i.Matches("marco RELATORIO")).ToList();
            expect(found.Count == 1 && found[0].FileName == "cap-0007", "Biblioteca: busca pelo texto, sem acentos");
            expect(all.Count(i => i.Matches("cap-0899")) == 1, "Biblioteca: busca pelo nome");
            expect(clock.ElapsedMilliseconds < 3000, $"Biblioteca: listar e buscar levou {clock.ElapsedMilliseconds} ms");
        }
    }
}
