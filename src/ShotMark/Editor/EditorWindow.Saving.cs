using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ShotMark.Core;
using ShotMark.Platform;
using ShotMark.Services;

namespace ShotMark.Editor
{
    /// <summary>Keeping edits: the project file, what happens when it cannot be written, and the copy on the clipboard.</summary>
    public partial class EditorWindow
    {
        // ---- project file ----------------------------------------------------------

        private static readonly TimeSpan AutosaveDelay = TimeSpan.FromSeconds(1.5);

        /// <summary>Documents that are no longer open but whose last changes are not on disk yet.</summary>
        private readonly List<CaptureDocument> _unsaved = new List<CaptureDocument>();
        private readonly DispatcherTimer _retryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };

        /// <summary>The last write of the open document.</summary>
        private Task _saving = Task.CompletedTask;
        /// <summary>The app queued the first save of this capture and the file was not seen on disk yet.</summary>
        private bool _firstSavePending;
        private int _saveFailures;
        /// <summary>The last write of each document whose result was not dealt with yet: its document may not be open any more.</summary>
        private readonly Dictionary<CaptureDocument, Task> _writing = new Dictionary<CaptureDocument, Task>();
        private bool _asking;
        private bool _closed;
        private bool _closeConfirmed;
        private TaskCompletionSource<bool>? _closeDecision;

        private void InitSaving()
        {
            _retryTimer.Tick += (_, _) => RetryUnsaved();
            _clipboardTimer.Tick += (_, _) => SyncClipboard();
            Deactivated += (_, _) =>
            {
                // The user may be about to paste in another program: what is on the clipboard must be right by now.
                if (!_inlineHold) CloseInlineEditor(commit: true);
                FlushClipboard();
                _leftSinceOpened = true;
            };
            Closed += (_, _) =>
            {
                _closed = true;
                _autosave.Stop();
                _retryTimer.Stop();
                _clipboardTimer.Stop();
            };
        }

        private static bool SamePath(string? a, string? b) =>
            a != null && b != null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

        /// <summary>Queues the document for writing. Every error ends up in the task.</summary>
        private static Task StartSave(CaptureDocument doc, string? path = null)
        {
            try { return DocumentStore.SaveAsync(doc, path ?? doc.FilePath ?? Library.NewPath()); }
            catch (Exception ex) { return Task.FromException(ex); }
        }

        /// <summary>Saves pending edits. The document is read right away; the file is written in the background.</summary>
        private async void SaveCurrent(bool showStatus)
        {
            _autosave.Stop();
            if (_doc == null || !_dirty) return;
            var doc = _doc;
            _dirty = false;
            var saving = _saving = _writing[doc] = StartSave(doc);
            try
            {
                try { await saving; }
                finally { if (_writing.GetValueOrDefault(doc) == saving) _writing.Remove(doc); }
                if (showStatus) SetStatus($"Salvo em {doc.FilePath}");
                else if (_saveFailures > 0 && ReferenceEquals(doc, _doc)) SetStatus("As alterações pendentes foram salvas.");
                if (ReferenceEquals(doc, _doc)) _saveFailures = 0;
                RefreshLibrary();
            }
            catch (Exception ex)
            {
                Log.Error("Salvar captura", ex);
                if (ReferenceEquals(doc, _doc)) RetryCurrentLater(ex);
                else KeepUnsaved(doc, ex);
            }
            UpdateUi();
        }

        /// <summary>The open document could not be written: it stays marked as changed and is tried again by itself.</summary>
        private void RetryCurrentLater(Exception error)
        {
            if (_closed) return;
            if (_doc != null) _doc.SaveError = error;
            _dirty = true;
            int seconds = Math.Min(30, 3 << Math.Min(4, _saveFailures++));
            _autosave.Interval = TimeSpan.FromSeconds(seconds);
            _autosave.Start();
            SetStatus($"Não foi possível salvar: {Explain(error)} Nova tentativa em {seconds} s.");
        }

        /// <summary>
        /// The first save of a new capture failed (the app queues it before the editor opens). Without this the
        /// editor would take the capture for saved and let it go.
        /// </summary>
        internal void SaveFailed(CaptureDocument doc, Exception error)
        {
            if (doc.FilePath != null) return; // a later save got through or is on its way
            if (ReferenceEquals(doc, _doc))
            {
                RetryCurrentLater(error);
                UpdateUi();
            }
            else
            {
                KeepUnsaved(doc, error);
            }
        }

        private void KeepUnsaved(CaptureDocument doc, Exception error)
        {
            if (_closed || doc.Deleted) return;
            doc.SaveError = error;
            if (!_unsaved.Contains(doc)) _unsaved.Add(doc);
            _retryTimer.Start();
            AskAboutUnsaved(error);
        }

        /// <summary>The cause is often gone after a moment (another program had the file open): keep trying quietly.</summary>
        private async void RetryUnsaved()
        {
            _retryTimer.Stop();
            foreach (var doc in _unsaved.ToList())
            {
                if (!_unsaved.Contains(doc)) continue; // deleted, discarded or opened again while another one was written
                try
                {
                    await StartSave(doc);
                    if (_unsaved.Remove(doc)) SetStatus($"As alterações de \"{doc.DisplayName}\" foram salvas.");
                    RefreshLibrary();
                }
                catch (Exception ex)
                {
                    doc.SaveError = ex;
                    Log.Info("Nova tentativa de salvar falhou: " + ex.Message);
                }
            }
            if (_unsaved.Count > 0 && !_closed) _retryTimer.Start();
            else if (_asking && _closeDecision == null) SaveFailedDialog.Dismiss();
        }

        /// <summary>After switching to another capture: says that the previous one is not saved and what can be done.</summary>
        private async void AskAboutUnsaved(Exception error)
        {
            if (_asking || !IsVisible) return;
            _asking = true;
            try
            {
                while (_unsaved.Count > 0 && !_closed)
                {
                    // "Later" keeps the document in memory; closing the editor asks again.
                    if (!await ResolveUnsavedAsync(_unsaved[0], error)) break;
                }
            }
            catch (Exception ex)
            {
                Log.Error("Perguntar sobre captura não salva", ex);
            }
            finally
            {
                _asking = false;
            }
        }

        /// <summary>Asks until the document is saved or given up. False when the user wants to decide later.</summary>
        private async Task<bool> ResolveUnsavedAsync(CaptureDocument doc, Exception error)
        {
            while (true)
            {
                // Each document has its own reason: the message may name its file.
                var reason = doc.SaveError ?? error;
                var choice = await SaveFailedDialog.ShowAsync(this, doc.DisplayName, Explain(reason), reason is SavedToCopyException);
                bool open = ReferenceEquals(doc, _doc);
                if (open ? !_dirty : !_unsaved.Contains(doc)) return true; // a retry got through meanwhile
                string? path = null;
                switch (choice)
                {
                    case SaveFailedChoice.Later:
                        return false;
                    case SaveFailedChoice.Discard:
                        if (doc.FilePath != null) DocumentStore.KeepCopy(doc.FilePath);
                        if (open)
                        {
                            _dirty = false;
                            _saving = Task.CompletedTask; // or closing would ask about the failed save again
                            _firstSavePending = false;
                        }
                        else
                        {
                            _unsaved.Remove(doc);
                        }
                        return true;
                    case SaveFailedChoice.SaveAs:
                        path = await PickSavePathAsync(new[] { FileType("Projeto ShotMark (*.smk)", "smk") }, 0, doc.DisplayName,
                            DefaultDocumentFolder(Environment.SpecialFolder.MyDocuments));
                        if (path == null) continue;
                        break;
                }
                string? before = doc.FilePath;
                try
                {
                    var saving = StartSave(doc, path);
                    if (open)
                    {
                        _dirty = false;
                        _saving = saving;
                    }
                    await saving;
                    _unsaved.Remove(doc);
                    if (before != null && !SamePath(before, doc.FilePath)) DocumentStore.ForgetCopy(before);
                    SetStatus($"Salvo em {doc.FilePath}");
                    RefreshLibrary();
                    UpdateUi();
                    return true;
                }
                catch (Exception ex)
                {
                    Log.Error("Salvar captura", ex);
                    if (ReferenceEquals(doc, _doc)) _dirty = true;
                    else if (!_unsaved.Contains(doc)) _unsaved.Add(doc);
                    if (path != null) doc.FilePath = before; // the next attempts go to its own file again, not to the place that failed
                    doc.SaveError = error = ex;
                }
            }
        }

        // ---- closing ---------------------------------------------------------------

        /// <summary>Closes the editor. False when edits could not be saved and the user chose to keep it open.</summary>
        internal async Task<bool> TryCloseAsync()
        {
            Close();
            if (_closed) return true;
            var decision = _closeDecision;
            return decision != null && await decision.Task;
        }

        /// <summary>Writes everything that is pending and waits for it. Returns the first error, or null when all is on disk.</summary>
        private Exception? SaveEverythingNow()
        {
            _autosave.Stop();
            var saves = _unsaved.Select(d => (Doc: d, Task: StartSave(d))).ToList();
            if (_doc != null && _dirty)
            {
                _dirty = false;
                _saving = StartSave(_doc);
            }
            DocumentStore.FlushPending();
            // A capture closed right after it was made: the app queued its first save and the result is not known here yet.
            if (_firstSavePending && _doc != null && _saving.IsCompletedSuccessfully && (_doc.FilePath == null || !File.Exists(_doc.FilePath)))
            {
                _saving = StartSave(_doc);
                DocumentStore.FlushPending();
            }

            Exception? first = null;
            // Switched away from a moment ago, and the failure of its save was not reported here yet.
            foreach (var (doc, task) in _writing)
            {
                if (task.IsCompletedSuccessfully || doc.Deleted || ReferenceEquals(doc, _doc) || _unsaved.Contains(doc)) continue;
                _unsaved.Add(doc);
                doc.SaveError = Reason(task);
                first ??= doc.SaveError;
            }
            foreach (var (doc, task) in saves)
            {
                if (task.IsCompletedSuccessfully)
                {
                    _unsaved.Remove(doc);
                    continue;
                }
                doc.SaveError = Reason(task);
                first ??= doc.SaveError;
            }
            if (_doc != null && !_saving.IsCompletedSuccessfully)
            {
                _dirty = true;
                _doc.SaveError = Reason(_saving);
                first ??= _doc.SaveError;
            }
            return first;
        }

        /// <summary>The usual reasons in Portuguese (.NET only gives them in English); the log keeps the original text.</summary>
        internal static string Explain(Exception error)
        {
            int code = error.HResult & 0xFFFF; // Win32 code on Windows, errno elsewhere
            bool windows = OperatingSystem.IsWindows();
            switch (error)
            {
                case UnauthorizedAccessException: return "sem permissão para gravar na pasta da biblioteca.";
                case DirectoryNotFoundException or DriveNotFoundException: return "a pasta da biblioteca não foi encontrada.";
                case PathTooLongException: return "o caminho do arquivo é longo demais.";
                case IOException when windows ? code is 32 or 33 : code is 11 or 16: return "o arquivo está aberto em outro programa.";
                case IOException when windows ? code is 39 or 112 : code is 28 or 122: return "o disco está cheio.";
                default: return error.Message.TrimEnd('.', ' ') + ".";
            }
        }

        private static Exception Reason(Task task) =>
            task.Exception?.InnerException ?? new IOException("a gravação está demorando demais.");

        /// <summary>True when the window may close now; otherwise it stays open and the user is asked about each document.</summary>
        private bool ReadyToClose(WindowCloseReason reason)
        {
            if (_closeConfirmed) return true;
            var error = SaveEverythingNow();
            if (error == null) return true;
            Log.Error("Salvar ao fechar o editor", error);
            if (reason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
            {
                // Nobody can answer a question now: leave a copy where the next start finds it.
                if (_doc != null && _dirty) RescueCopies.Save(_doc);
                foreach (var doc in _unsaved) RescueCopies.Save(doc);
                return true;
            }
            if (_closeDecision == null) ConfirmClose(error);
            return false;
        }

        private async void ConfirmClose(Exception error)
        {
            var decision = _closeDecision = new TaskCompletionSource<bool>();
            bool close = await ResolveEverythingAsync(error);
            _closeDecision = null;
            if (close)
            {
                _closeConfirmed = true;
                Close();
            }
            decision.TrySetResult(close);
        }

        /// <summary>Asks about each document that could not be saved. False when the user wants to keep working instead.</summary>
        private async Task<bool> ResolveEverythingAsync(Exception error)
        {
            bool resolved = true;
            SaveFailedDialog.Dismiss(); // the question about another capture, if open, is asked again below
            _asking = true;
            try
            {
                if (!IsVisible) Show();
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                while (resolved && (_unsaved.Count > 0 || (_doc != null && _dirty)))
                    resolved = await ResolveUnsavedAsync(_unsaved.Count > 0 ? _unsaved[0] : _doc!, error);
            }
            catch (Exception ex)
            {
                Log.Error("Perguntar sobre capturas não salvas", ex);
                resolved = false;
            }
            _asking = false;
            if (!resolved)
            {
                if (_dirty) RetryCurrentLater(_doc?.SaveError ?? error);
                if (_unsaved.Count > 0) _retryTimer.Start();
            }
            return resolved;
        }

        /// <summary>Writes every pending edit before something ends the program from outside (the installer of an update).</summary>
        internal async Task<bool> SaveAllAsync()
        {
            CloseInlineEditor(commit: true);
            var error = SaveEverythingNow();
            UpdateUi();
            return error == null || await ResolveEverythingAsync(error);
        }

        // ---- clipboard ---------------------------------------------------------------

        private readonly DispatcherTimer _clipboardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.5) };
        private int _revision;          // grows with every change, of any document
        private int _copiedRevision;    // the change the clipboard already shows
        private int _clipboardRequest;  // our copy that later edits may replace
        private (string Path, long Token)? _copiedFile;
        private long _openedToken;      // what the clipboard said when the document was opened (0 = unknown, or our copy was on its way)
        private bool _leftSinceOpened;  // another program may have copied something since then

        /// <summary>A document was just opened: nothing to update until it is edited.</summary>
        private void ResetClipboardSync()
        {
            _clipboardTimer.Stop();
            _copiedRevision = ++_revision;
            _clipboardRequest = ImageClipboard.Latest;
            _copiedFile = null;
            _openedToken = ImageClipboard.IsCopying ? 0 : PlatformServices.Current.ClipboardToken;
            _leftSinceOpened = ImageClipboard.IsCopying; // then only that copy counts
        }

        /// <summary>
        /// The first edit of a capture is copied even when nothing of ours is on the clipboard (a capture from the library,
        /// or automatic copying turned off), unless something was copied after the capture was opened.
        /// </summary>
        private bool ClipboardUntouchedSinceOpened()
        {
            if (_clipboardRequest != ImageClipboard.Latest) return false;
            return !_leftSinceOpened || (_openedToken != 0 && PlatformServices.Current.ClipboardToken == _openedToken);
        }

        private void QueueClipboardSync()
        {
            _revision++;
            _clipboardTimer.Stop();
            _clipboardTimer.Start();
        }

        /// <summary>
        /// Whether the picture on the clipboard is an outdated version of this document. If the user copied something
        /// else meanwhile there is nothing to update, and what they copied stays.
        /// </summary>
        private bool ClipboardOutdated()
        {
            if (_doc == null || _copiedRevision == _revision || !AppSettings.Current.CopyEditsToClipboard) return false;
            if (ImageClipboard.Holds(_clipboardRequest) || ClipboardUntouchedSinceOpened()) return true;
            RefreshCopiedFile();
            _copiedRevision = _revision;
            return false;
        }

        /// <summary>Keeps the clipboard in step with the edits, so Ctrl+V elsewhere pastes the edited image.</summary>
        private async void SyncClipboard()
        {
            _clipboardTimer.Stop();
            if (Surface.IsDragging)
            {
                _clipboardTimer.Start(); // not in the middle of a stroke
                return;
            }
            if (!ClipboardOutdated()) return;
            using var edited = Flattened();
            if (edited != null && !await CopyImageAsync(edited, ImageClipboard.Layers) && !_closed) _clipboardTimer.Start();
        }

        /// <summary>
        /// Same, finished on return. Used whenever the user may paste next or this window stops looking after the
        /// document: a capture without its redactions must not stay behind on the clipboard.
        /// </summary>
        private void FlushClipboard()
        {
            _clipboardTimer.Stop();
            if (!ClipboardOutdated()) return;
            var edited = Flattened();
            if (edited == null) return;
            string? layers = ImageClipboard.Layers;
            bool ok = ImageClipboard.SetNow(edited, layers);
            _clipboardRequest = ImageClipboard.Latest;
            if (ok) CopyLanded(_revision);
            else KeepCopying(edited, layers, _clipboardRequest); // on its own: the window may be closing
        }

        private static async void KeepCopying(Bitmap image, string? layers, int request)
        {
            for (int i = 0; i < 20 && ImageClipboard.Holds(request); i++)
            {
                await Task.Delay(300);
                if (!ImageClipboard.Holds(request)) return;
                var copying = ImageClipboard.SetAsync(image, layers);
                request = ImageClipboard.Latest;
                if (await copying) return;
            }
        }

        private async Task<bool> CopyImageAsync(Bitmap image, string? layers)
        {
            int revision = _revision;
            var copying = ImageClipboard.SetAsync(image, layers);
            _clipboardRequest = ImageClipboard.Latest;
            if (!await copying) return false;
            CopyLanded(revision);
            return true;
        }

        private void CopyLanded(int revision)
        {
            _copiedRevision = Math.Max(_copiedRevision, revision);
            _openedToken = 0; // from now on only our own copy may be replaced
            _leftSinceOpened = true;
        }

        /// <summary>"Copiar como arquivo" puts a path on the clipboard; as long as it is there, the file follows the edits.</summary>
        private void RefreshCopiedFile()
        {
            if (_copiedFile is not (string path, long token)) return;
            if (token == 0 || PlatformServices.Current.ClipboardToken != token)
            {
                _copiedFile = null;
                return;
            }
            try
            {
                var now = ExportTempPng(Flattened()); // by itself, so a crop still being adjusted stays pending
                if (now != null && !SamePath(now, path)) PutFileOnClipboard(now);
            }
            catch (Exception ex)
            {
                Log.Error("Atualizar o arquivo copiado", ex);
            }
        }

        private bool PutFileOnClipboard(string path)
        {
            ImageClipboard.Cancel(); // a picture still on its way would replace the file
            if (!PlatformServices.Current.SetClipboardFiles(new[] { path })) return false;
            _copiedFile = (path, PlatformServices.Current.ClipboardToken);
            return true;
        }
    }
}
