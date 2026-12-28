using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using ShotMark.Core;
using ShotMark.Editor;
using ShotMark.Platform;

namespace ShotMark.Services
{
    /// <summary>
    /// Checks of the editor window for <see cref="SmokeTest"/>: what is on the clipboard after an edit, what happens
    /// when a file cannot be written, and the library list. The window is never shown, so no settings are saved.
    /// </summary>
    internal static class EditorSmoke
    {
        /// <summary>A platform without a system behind it, except for a clipboard made of a picture and a counter.</summary>
        public class FakeClipboard : DispatchProxy
        {
            private static readonly IPlatform Rest = new NullPlatform();
            public Bitmap? Image;
            public long Token = 1;
            public bool Busy;

            private bool Put(Bitmap image)
            {
                if (Busy) return false;
                // A copy: the caller may dispose of its picture.
                Image = ImageUtil.Decode(new MemoryStream(ImageUtil.EncodePngFast(image)));
                Token++;
                return true;
            }

            protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
            {
                "get_ClipboardToken" => Token,
                nameof(IPlatform.SetClipboardImage) => Put((Bitmap)args![0]!),
                nameof(IPlatform.PrepareClipboardImage) => (Func<bool>)(() => Put((Bitmap)args![0]!)),
                nameof(IPlatform.GetClipboardImage) => Image,
                nameof(IPlatform.SetClipboardFiles) => ++Token > 0,
                _ => method.Invoke(Rest, args),
            };
        }

        public static async Task RunAsync(Bitmap image, string folder, Action<bool, string> expect)
        {
            var settings = AppSettings.Current;
            var oldPlatform = PlatformServices.Current;
            string oldFolder = settings.LibraryFolder;
            bool oldSync = settings.CopyEditsToClipboard;
            string library = Path.Combine(folder, "biblioteca");
            if (Directory.Exists(library)) Directory.Delete(library, recursive: true);
            if (File.Exists(library)) File.Delete(library);
            Directory.CreateDirectory(library);
            var proxy = DispatchProxy.Create<IPlatform, FakeClipboard>();
            var clip = (FakeClipboard)(object)proxy;
            EditorWindow? window = null;
            try
            {
                PlatformServices.Current = proxy;
                settings.LibraryFolder = library;
                settings.CopyEditsToClipboard = true;
                window = new EditorWindow();
                await Clipboard(window, clip, image, expect);
                await Saving(window, image, library, expect);
                await LibraryList(window, library, expect);
                Numbers(expect);
                expect(await window.TryCloseAsync(), "Editor: não fechou com tudo salvo");
            }
            finally
            {
                window?.Close();
                PlatformServices.Current = oldPlatform;
                settings.LibraryFolder = oldFolder;
                settings.CopyEditsToClipboard = oldSync;
            }
        }

        /// <summary>Waits for something that happens by itself, instead of a fixed time a busy machine may exceed.</summary>
        private static async Task<bool> Until(Func<bool> done, int seconds = 15)
        {
            for (int i = 0; i < seconds * 20 && !done(); i++) await Task.Delay(50);
            return done();
        }

        private static void Press(EditorWindow w, Key key, KeyModifiers mods = KeyModifiers.Control) =>
            w.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Source = w, Key = key, KeyModifiers = mods });

        private static RectangleAnnotation Cover(string name = "Tarja") =>
            new RectangleAnnotation { X1 = 0, Y1 = 0, X2 = 100, Y2 = 100, Filled = true, ColorHex = "#FF00FF00", Name = name };

        private static bool Covered(FakeClipboard clip)
        {
            if (clip.Image == null) return false;
            var p = ImageUtil.ToBgra(clip.Image);
            int i = (50 * clip.Image.PixelSize.Width + 50) * 4;
            return p[i] < 10 && p[i + 1] > 245 && p[i + 2] < 10;
        }

        /// <summary>What the app does with a new capture.</summary>
        private static async Task<CaptureDocument> Capture(EditorWindow w, Bitmap image)
        {
            var doc = new CaptureDocument(image);
            var copying = ImageClipboard.SetAsync(image);
            w.OpenDocument(doc);
            await copying;
            return doc;
        }

        private static async Task Clipboard(EditorWindow w, FakeClipboard clip, Bitmap image, Action<bool, string> expect)
        {
            await Capture(w, image);
            expect(clip.Image != null && !Covered(clip), "Área de transferência: a captura original deveria estar lá");
            w.Surface.AddLayer(Cover());
            Press(w, Key.S);
            expect(Covered(clip), "Área de transferência: Ctrl+S deixou a imagem sem a tarja");
            Press(w, Key.Z);
            Press(w, Key.S);
            expect(!Covered(clip), "Área de transferência: desfazer não chegou");
            Press(w, Key.Y);
            expect(await Until(() => Covered(clip)), "Área de transferência: a edição não chegou sozinha");

            await Capture(w, image);
            w.Surface.AddLayer(Cover());
            w.OpenDocument(new CaptureDocument(image));
            expect(Covered(clip), "Área de transferência: abrir outra captura deixou a imagem sem a tarja");

            await Capture(w, image);
            clip.Token++; // another program copied something
            w.Surface.AddLayer(Cover());
            Press(w, Key.S);
            await Task.Delay(700);
            expect(!Covered(clip), "Área de transferência: o que o usuário copiou em outro programa foi substituído");

            // Nothing of ours on the clipboard: the first edit is still copied, unless something was copied after opening.
            clip.Token++;
            clip.Image = null;
            w.OpenDocument(new CaptureDocument(image));
            w.Surface.AddLayer(Cover());
            Press(w, Key.S);
            expect(Covered(clip), "Área de transferência: a edição de uma captura antiga não foi copiada");
            clip.Token++;
            clip.Image = null;
            Press(w, Key.Z);
            Press(w, Key.S);
            expect(clip.Image == null, "Área de transferência: a edição substituiu o que foi copiado depois de abrir");

            // A newer capture is on the clipboard already when the editor opens it.
            await Capture(w, image);
            w.Surface.AddLayer(Cover());
            await Capture(w, image);
            expect(!Covered(clip), "Área de transferência: a captura anterior substituiu a nova");

            // Another program holds the clipboard for a moment.
            clip.Busy = true;
            w.Surface.AddLayer(Cover());
            Press(w, Key.S);
            clip.Busy = false;
            expect(await Until(() => Covered(clip)), "Área de transferência: não tentou de novo depois de ocupada");

            // The copied file follows the edits by itself; a crop still being adjusted is not applied by that.
            var doc = await Capture(w, image);
            w.MoreButton.ContextMenu!.Items.OfType<MenuItem>().First(i => (string?)i.Header == "Copiar como arquivo")
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            w.Surface.AddLayer(Cover());
            Press(w, Key.X, KeyModifiers.None);
            w.Surface.Press(new Point(20, 20));
            w.Surface.Drag(new Point(500, 500));
            w.Surface.Release();
            await Task.Delay(900);
            expect(w.Surface.PendingCrop != null && doc.Image.PixelSize == image.PixelSize, "Copiar como arquivo: o recorte pendente foi aplicado sozinho");
            Press(w, Key.V, KeyModifiers.None);
            w.OpenDocument(doc);
            Press(w, Key.Z);
            expect(doc.Annotations.Count == 0, "Abrir de novo a captura aberta: perdeu o desfazer");

            // Layers travel with the picture, until something else is copied.
            await ImageClipboard.SetAsync(image, "[]");
            expect(ImageClipboard.Layers == "[]", "Camadas copiadas: sumiram");
            clip.Token++;
            expect(ImageClipboard.Layers == null, "Camadas copiadas: continuaram depois de outra cópia");
        }

        private static bool Unsaved(EditorWindow w) => (w.Title ?? "").Contains('•');

        private static async Task Saving(EditorWindow w, Bitmap image, string library, Action<bool, string> expect)
        {
            var doc = await Capture(w, image);
            await Task.Run(() => DocumentStore.FlushPending());
            expect(doc.FilePath != null && File.Exists(doc.FilePath), "Salvar: a captura não foi para a biblioteca");

            // The folder disappears and a file takes its place: nothing can be written.
            string aside = library + "-fora";
            if (Directory.Exists(aside)) Directory.Delete(aside, recursive: true);
            Directory.Move(library, aside);
            File.WriteAllText(library, "");
            try
            {
                w.Surface.AddLayer(Cover("Importante"));
                Press(w, Key.S);
                expect(await Until(() => Unsaved(w) && !DocumentStore.IsPending(doc.FilePath!)), "Salvar: a falha marcou a captura como salva");
                w.OpenDocument(new CaptureDocument(image));
                expect(await Until(() => Unsaved(w)), "Salvar: a falha da captura nova passou despercebida");
            }
            finally
            {
                File.Delete(library);
                Directory.Move(aside, library);
            }
            // Both are tried again by themselves.
            expect(await Until(() => !Unsaved(w)), "Salvar: a captura aberta não foi salva depois que a pasta voltou");
            expect(await Until(() => DocumentStore.Load(doc.FilePath!).Annotations.Any(a => a.Name == "Importante")), "Salvar: as alterações da captura anterior foram perdidas");
        }

        /// <summary>A late save starts another reload, which takes the place of the one asked for here: wait for the last.</summary>
        private static async Task RefreshLibrary(EditorWindow w)
        {
            w.RefreshLibraryPublic();
            Task last;
            do
            {
                last = w.LibraryRefresh;
                await last;
            } while (!ReferenceEquals(last, w.LibraryRefresh));
        }

        private static async Task LibraryList(EditorWindow w, string library, Action<bool, string> expect)
        {
            var start = new DateTime(2024, 1, 1, 12, 0, 0);
            string one = Directory.GetFiles(library, "*.smk").First();
            for (int i = 0; i < 400; i++)
            {
                string path = Path.Combine(library, i == 0 ? "Orçamento antigo.smk" : $"Captura {start.AddDays(i):yyyy-MM-dd HH.mm.ss}.smk");
                File.Copy(one, path);
                File.SetLastWriteTime(path, start.AddDays(i));
            }
            int total = Directory.GetFiles(library, "*.smk").Length;
            await RefreshLibrary(w);
            expect(w.LibraryShown.Count == total, $"Biblioteca: {w.LibraryShown.Count} de {total} capturas");
            var first = w.LibraryShown[0];

            expect(ToolTip.GetPlacement(w.CaptureFullButton) == PlacementMode.Bottom, "Dicas: não podem ficar embaixo do mouse");
            // The search box starts a search of its own, which may take the place of the one asked for here.
            w.LibrarySearch.Text = "orcamento";
            await w.ApplyLibraryFilterAsync();
            expect(await Until(() => w.LibraryShown.Count == 1 && w.LibraryShown[0].FileName == "Orçamento antigo"), "Biblioteca: a busca não achou a captura mais antiga");
            w.LibrarySearch.Text = "nada disso existe";
            await w.ApplyLibraryFilterAsync();
            expect(await Until(() => w.LibraryShown.Count == 0 && w.LibraryEmpty.IsVisible), "Biblioteca: busca sem resultado deveria avisar");
            w.LibrarySearch.Text = "";
            await w.ApplyLibraryFilterAsync();
            expect(await Until(() => w.LibraryShown.Count == total && ReferenceEquals(w.LibraryShown[0], first)), "Biblioteca: limpar a busca não trouxe tudo de volta");
            expect(w.LibraryList.SelectedItem is LibraryItem open && w.Title!.StartsWith(open.FileName, StringComparison.Ordinal), "Biblioteca: limpar a busca não voltou à captura aberta");
            expect(LibraryItem.DateInName("Captura 2024-02-03 12.30.45") == new DateTime(2024, 2, 3, 12, 30, 45), "Biblioteca: data no nome");
            var preview = DocumentStore.LoadPreview(one, 160, out var captured);
            expect(preview != null && captured is DateTime when && Math.Abs((DateTime.Now - when).TotalMinutes) < 5, "Biblioteca: miniatura e data do projeto");

            // A capture chosen in the list stays chosen when saving moves it to the front.
            var chosen = w.LibraryShown[200];
            w.LibraryList.SelectedItem = chosen;
            File.SetLastWriteTime(chosen.Path, DateTime.Now.AddMinutes(1));
            await RefreshLibrary(w);
            expect(ReferenceEquals(w.LibraryShown[0], chosen) && ReferenceEquals(w.LibraryList.SelectedItem, chosen), "Biblioteca: salvar desfez a seleção");

            // One list turned into the other in place.
            LibraryItem Item(int n) => new LibraryItem(Path.Combine(library, n + ".smk"), start.AddDays(n));
            var items = Enumerable.Range(0, 12).Select(Item).ToList();
            var shown = new AvaloniaList<LibraryItem>(items);
            var wanted = new List<LibraryItem> { Item(99), items[7], items[0], items[1], items[3], items[11] };
            EditorWindow.ReplaceItems(shown, wanted);
            expect(shown.SequenceEqual(wanted), "Biblioteca: atualização da lista");
        }

        private static void Numbers(Action<bool, string> expect)
        {
            expect(EditorWindow.TryNumber(" 50 % ", "%", 1, 800, out double v) && v == 50, "Número: 50 %");
            expect(EditorWindow.TryNumber("12,5px", "px", 1, 500, out v) && v == 12.5, "Número: 12,5px");
            expect(!EditorWindow.TryNumber("0", "%", 1, 800, out _) && !EditorWindow.TryNumber("abc", "%", 1, 800, out _), "Número: valores recusados");
            expect(KeyMap.BaseCharacter(Key.Oem6, "[") == '[', "Atalho de camadas: o caractere manda");
        }
    }
}
