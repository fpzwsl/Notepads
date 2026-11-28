namespace Notepads.Controls.TextEditor
{
    using System;
    using System.Collections.Generic;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Notepads.Commands;
    using Notepads.Controls.FindAndReplace;
    using Notepads.Controls.GoTo;
    using Notepads.Extensions;
    using Notepads.Models;
    using Notepads.Services;
    using Notepads.Utilities;
    using Windows.ApplicationModel.DataTransfer;
    using Windows.ApplicationModel.Resources;
    using Windows.Storage;
    using Windows.System;
    using Windows.UI.Core;
    using Windows.UI.Text;
    using Windows.UI.Xaml;
    using Windows.UI.Xaml.Controls;
    using Windows.UI.Xaml.Controls.Primitives;
    using Windows.UI.Xaml.Input;

    public enum TextEditorMode
    {
        Editing = 0,
        DiffPreview
    }

    public enum FileModificationState
    {
        Untouched,
        Modified,
        RenamedMovedOrDeleted
    }

    public sealed partial class TextEditor : ITextEditor, IDisposable
    {
        public new event RoutedEventHandler Loaded;
        public new event RoutedEventHandler Unloaded;
        public new event KeyEventHandler KeyDown;
        public event EventHandler ModeChanged;
        public event EventHandler ModificationStateChanged;
        public event EventHandler FileModificationStateChanged;
        public event EventHandler LineEndingChanged;
        public event EventHandler EncodingChanged;
        public event EventHandler TextChanging;
        public event EventHandler ChangeReverted;
        public event EventHandler SelectionChanged;
        public event EventHandler FontZoomFactorChanged;
        public event EventHandler FileSaved;
        public event EventHandler FileReloaded;
        public event EventHandler FileRenamed;

        public Guid Id { get; set; }

        public INotepadsExtensionProvider ExtensionProvider;

        public string FileNamePlaceholder { get; set; } = string.Empty;

        public FileType FileType { get; private set; }

        public TextFile LastSavedSnapshot { get; private set; }

        public LineEnding? RequestedLineEnding { get; private set; }

        public Encoding RequestedEncoding { get; private set; }

        public string EditingFileName { get; private set; }

        public string EditingFilePath { get; private set; }

        private StorageFile _editingFile;

        public StorageFile EditingFile
        {
            get => _editingFile;
            private set
            {
                _editingFile = value;
                UpdateDocumentInfo();
            }
        }

        private void UpdateDocumentInfo()
        {
            if (EditingFile == null)
            {
                EditingFileName = null;
                EditingFilePath = null;
                FileType = FileTypeUtility.GetFileTypeByFileName(FileNamePlaceholder);
            }
            else
            {
                EditingFileName = EditingFile.Name;
                EditingFilePath = EditingFile.Path;
                FileType = FileTypeUtility.GetFileTypeByFileName(EditingFile.Name);
            }

            TextEditorCore?.SetSyntaxLanguage(FileTypeUtility.GetFileExtension(EditingFileName ?? FileNamePlaceholder));

            // Hide content preview if current file type is not supported for previewing
            if (!FileTypeUtility.IsPreviewSupported(FileType))
            {
                if (SplitPanel != null && SplitPanel.Visibility == Visibility.Visible)
                {
                    ShowHideContentPreview();
                }
            }
        }

        private bool _isModified;

        public bool IsModified
        {
            get => _isModified;
            private set
            {
                if (_isModified != value)
                {
                    _isModified = value;
                    ModificationStateChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public FileModificationState FileModificationState
        {
            get => _fileModificationState;
            private set
            {
                if (_fileModificationState != value)
                {
                    _fileModificationState = value;
                    FileModificationStateChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        private bool _loaded;

        private FileModificationState _fileModificationState;

        private bool _isContentPreviewPanelOpened;

        private readonly ResourceLoader _resourceLoader = ResourceLoader.GetForCurrentView();

        private CancellationTokenSource _fileStatusCheckerCancellationTokenSource;

        private readonly int _fileStatusCheckerPollingRateInSec = 6;

        private readonly double _fileStatusCheckerDelayInSec = 0.3;

        private readonly SemaphoreSlim _fileStatusSemaphoreSlim = new SemaphoreSlim(1, 1);

        private TextEditorMode _mode = TextEditorMode.Editing;

        private readonly ICommandHandler<KeyRoutedEventArgs> _keyboardCommandHandler;

        private IContentPreviewExtension _contentPreviewExtension;

        private SearchContext _lastSearchContext = new SearchContext(string.Empty);

        private ChunkedTextDocument _chunkedDocument;
        private readonly SemaphoreSlim _chunkedFileOperation = new SemaphoreSlim(1, 1);

        public bool IsChunkedDocument => _chunkedDocument != null;

        public TextEditorMode Mode
        {
            get => _mode;
            private set
            {
                if (_mode != value)
                {
                    _mode = value;
                    ModeChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public bool DisplayLineNumbers
        {
            get => TextEditorCore.DisplayLineNumbers;
            set
            {
                TextEditorCore.DisplayLineNumbers = value;
                ChunkedTextEditorView.SetLineNumbers(value);
            }
        }

        public bool DisplayLineHighlighter
        {
            get => TextEditorCore.DisplayLineHighlighter;
            set
            {
                TextEditorCore.DisplayLineHighlighter = value;
                ChunkedTextEditorView.SetLineHighlighter(value);
            }
        }

        public TextEditor()
        {
            InitializeComponent();

            TextEditorCore.TextChanging += TextEditorCore_OnTextChanging;
            TextEditorCore.SelectionChanged += TextEditorCore_OnSelectionChanged;
            TextEditorCore.KeyDown += TextEditorCore_OnKeyDown;
            TextEditorCore.CopyTextToWindowsClipboardRequested += TextEditorCore_CopyTextToWindowsClipboardRequested;
            TextEditorCore.CutSelectedTextToWindowsClipboardRequested += TextEditorCore_CutSelectedTextToWindowsClipboardRequested;
            TextEditorCore.ContextFlyout = new TextEditorContextFlyout(this, TextEditorCore);

            // Init shortcuts
            _keyboardCommandHandler = GetKeyboardCommandHandler();

            ThemeSettingsService.OnThemeChanged += ThemeSettingsService_OnThemeChanged;

            base.Loaded += TextEditor_Loaded;
            base.Unloaded += TextEditor_Unloaded;
            base.KeyDown += TextEditor_KeyDown;

            TextEditorCore.FontZoomFactorChanged += TextEditorCore_OnFontZoomFactorChanged;
            TextEditorCore.FontSizeChanged += TextEditorCore_OnFontSizeChanged;
            TextEditorCore.RenderingSettingsChanged += TextEditorCore_OnRenderingSettingsChanged;
            TextEditorCore.TextWrappingChanged += TextEditorCore_OnTextWrappingChanged;
            ChunkedTextEditorView.TextChanging += ChunkedTextEditorView_OnTextChanging;
            ChunkedTextEditorView.SelectionChanged += ChunkedTextEditorView_OnSelectionChanged;
            ChunkedTextEditorView.PreviewKeyDown += TextEditorCore_OnKeyDown;
        }

        private void TextEditor_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            KeyDown?.Invoke(this, e);
        }

        // Unhook events and clear state
        public void Dispose()
        {
            StopCheckingFileStatus();

            TextEditorCore.TextChanging -= TextEditorCore_OnTextChanging;
            TextEditorCore.SelectionChanged -= TextEditorCore_OnSelectionChanged;
            TextEditorCore.KeyDown -= TextEditorCore_OnKeyDown;
            TextEditorCore.CopyTextToWindowsClipboardRequested -= TextEditorCore_CopyTextToWindowsClipboardRequested;
            TextEditorCore.CutSelectedTextToWindowsClipboardRequested -= TextEditorCore_CutSelectedTextToWindowsClipboardRequested;

            if (TextEditorCore.ContextFlyout is TextEditorContextFlyout contextFlyout)
            {
                contextFlyout.Dispose();
            }

            ThemeSettingsService.OnThemeChanged -= ThemeSettingsService_OnThemeChanged;

            Unloaded?.Invoke(this, new RoutedEventArgs());

            base.Loaded -= TextEditor_Loaded;
            base.Unloaded -= TextEditor_Unloaded;
            base.KeyDown -= TextEditor_KeyDown;

            TextEditorCore.FontZoomFactorChanged -= TextEditorCore_OnFontZoomFactorChanged;
            TextEditorCore.FontSizeChanged -= TextEditorCore_OnFontSizeChanged;
            TextEditorCore.RenderingSettingsChanged -= TextEditorCore_OnRenderingSettingsChanged;
            ChunkedTextEditorView.TextChanging -= ChunkedTextEditorView_OnTextChanging;
            ChunkedTextEditorView.SelectionChanged -= ChunkedTextEditorView_OnSelectionChanged;
            ChunkedTextEditorView.PreviewKeyDown -= TextEditorCore_OnKeyDown;
            TextEditorCore.TextWrappingChanged -= TextEditorCore_OnTextWrappingChanged;
            ChunkedTextEditorView.Dispose();
            _chunkedDocument?.Dispose();
            _chunkedDocument = null;

            _contentPreviewExtension?.Dispose();

            if (SplitPanel != null)
            {
                SplitPanel.KeyDown -= SplitPanel_OnKeyDown;
                UnloadObject(SplitPanel);
            }

            if (SideBySideDiffViewer != null)
            {
                SideBySideDiffViewer.OnCloseEvent -= SideBySideDiffViewer_OnCloseEvent;
                SideBySideDiffViewer.Dispose();
                UnloadObject(SideBySideDiffViewer);
            }

            if (FindAndReplacePlaceholder != null && FindAndReplacePlaceholder.Content is FindAndReplaceControl findAndReplaceControl)
            {
                findAndReplaceControl.Dispose();
                UnloadObject(FindAndReplacePlaceholder);
            }

            if (GoToPlaceholder != null && GoToPlaceholder.Content is GoToControl goToControl)
            {
                goToControl.Dispose();
                UnloadObject(GoToPlaceholder);
            }

            if (GridSplitter != null)
            {
                UnloadObject(GridSplitter);
            }

            _fileStatusSemaphoreSlim.Dispose();
            TextEditorCore.Dispose();
        }

        private async void ThemeSettingsService_OnThemeChanged(object sender, ElementTheme theme)
        {
            await Dispatcher.CallOnUIThreadAsync(() =>
            {
                if (Mode == TextEditorMode.DiffPreview)
                {
                    SideBySideDiffViewer.RenderDiff(LastSavedSnapshot.Content, TextEditorCore.GetText(), theme);
                    Task.Factory.StartNew(async () =>
                    {
                        await Dispatcher.CallOnUIThreadAsync(() => { SideBySideDiffViewer.Focus(); });
                    });
                }
            });
        }

        public async Task RenameAsync(string newFileName)
        {
            if (EditingFile == null)
            {
                FileNamePlaceholder = newFileName;
            }
            else
            {
                await EditingFile.RenameAsync(newFileName);
            }

            UpdateDocumentInfo();

            FileRenamed?.Invoke(this, EventArgs.Empty);
        }

        public string GetText()
        {
            if (IsChunkedDocument) return string.Empty;
            return TextEditorCore.GetText();
        }

        // Make sure this method is thread safe
        public TextEditorStateMetaData GetTextEditorStateMetaData()
        {
            TextEditorCore.GetScrollViewerPosition(out var horizontalOffset, out var verticalOffset);
            TextEditorCore.GetTextSelectionPosition(out var textSelectionStartPosition, out var textSelectionEndPosition);

            var metaData = new TextEditorStateMetaData
            {
                FileNamePlaceholder = FileNamePlaceholder,
                LastSavedEncoding = EncodingUtility.GetEncodingName(LastSavedSnapshot.Encoding),
                LastSavedLineEnding = LineEndingUtility.GetLineEndingName(LastSavedSnapshot.LineEnding),
                DateModifiedFileTime = LastSavedSnapshot.DateModifiedFileTime,
                HasEditingFile = EditingFile != null,
                IsModified = IsModified,
                SelectionStartPosition = textSelectionStartPosition,
                SelectionEndPosition = textSelectionEndPosition,
                WrapWord = TextEditorCore.TextWrapping == TextWrapping.Wrap ||
                           TextEditorCore.TextWrapping == TextWrapping.WrapWholeWords,
                ScrollViewerHorizontalOffset = horizontalOffset,
                ScrollViewerVerticalOffset = verticalOffset,
                FontZoomFactor = TextEditorCore.GetFontZoomFactor() / 100,
                IsContentPreviewPanelOpened = _isContentPreviewPanelOpened,
                IsInDiffPreviewMode = (Mode == TextEditorMode.DiffPreview)
            };

            if (RequestedEncoding != null)
            {
                metaData.RequestedEncoding = EncodingUtility.GetEncodingName(RequestedEncoding);
            }

            if (RequestedLineEnding != null)
            {
                metaData.RequestedLineEnding = LineEndingUtility.GetLineEndingName(RequestedLineEnding.Value);
            }

            return metaData;
        }

        private void TextEditor_Loaded(object sender, RoutedEventArgs e)
        {
            Loaded?.Invoke(this, e);

            StartCheckingFileStatusPeriodically();

            // Insert "Legacy Windows Notepad" style date and time if document starts with ".LOG"
            TextEditorCore.TryInsertNewLogEntry();
        }

        private void TextEditor_Unloaded(object sender, RoutedEventArgs e)
        {
            Unloaded?.Invoke(this, e);
            StopCheckingFileStatus();
        }

        public async void StartCheckingFileStatusPeriodically()
        {
            if (EditingFile == null) return;
            StopCheckingFileStatus();
            var cancellationTokenSource = new CancellationTokenSource();
            var cancellationToken = cancellationTokenSource.Token;
            _fileStatusCheckerCancellationTokenSource = cancellationTokenSource;

            try
            {
                await Task.Run(async () =>
                {
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(_fileStatusCheckerDelayInSec), cancellationToken);
                        LoggingService.LogInfo($"[{nameof(TextEditor)}] Checking file status for \"{EditingFile.Path}\".", consoleOnly: true);
                        await CheckAndUpdateFileStatusAsync(cancellationToken);
                        await Task.Delay(TimeSpan.FromSeconds(_fileStatusCheckerPollingRateInSec), cancellationToken);
                    }
                }, cancellationToken);
            }
            catch (TaskCanceledException)
            {
                // ignore
            }
            catch (ObjectDisposedException)
            {
                // ignore
            }
            catch (Exception ex)
            {
                LoggingService.LogError($"[{nameof(TextEditor)}] Failed to check status for file [{EditingFile?.Path}]: {ex.Message}");
            }
        }

        public void StopCheckingFileStatus()
        {
            if (_fileStatusCheckerCancellationTokenSource?.IsCancellationRequested == false)
            {
                _fileStatusCheckerCancellationTokenSource.Cancel();
            }
        }

        private async Task CheckAndUpdateFileStatusAsync(CancellationToken cancellationToken)
        {
            if (EditingFile == null) return;

            await _fileStatusSemaphoreSlim.WaitAsync(cancellationToken);

            if (cancellationToken.IsCancellationRequested)
            {
                _fileStatusSemaphoreSlim.Release();
                return;
            }

            FileModificationState? newState = null;

            if (!await FileSystemUtility.FileExistsAsync(EditingFile))
            {
                newState = FileModificationState.RenamedMovedOrDeleted;
            }
            else
            {
                long fileModifiedTime = await FileSystemUtility.GetDateModifiedAsync(EditingFile);
                newState = fileModifiedTime != LastSavedSnapshot.DateModifiedFileTime ?
                    FileModificationState.Modified :
                    FileModificationState.Untouched;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                _fileStatusSemaphoreSlim.Release();
                return;
            }

            await Dispatcher.CallOnUIThreadAsync(() =>
            {
                FileModificationState = newState.Value;
            });

            _fileStatusSemaphoreSlim.Release();
        }

        private KeyboardCommandHandler GetKeyboardCommandHandler()
        {
            return new KeyboardCommandHandler(new List<IKeyboardCommand<KeyRoutedEventArgs>>
            {
                new KeyboardCommand<KeyRoutedEventArgs>(true, false, false, VirtualKey.F, (args) => ShowFindAndReplaceControl(showReplaceBar: false)),
                new KeyboardCommand<KeyRoutedEventArgs>(true, false, true, VirtualKey.F, (args) => ShowFindAndReplaceControl(showReplaceBar: true)),
                new KeyboardCommand<KeyRoutedEventArgs>(true, false, false, VirtualKey.H, (args) => ShowFindAndReplaceControl(showReplaceBar: true)),
                new KeyboardCommand<KeyRoutedEventArgs>(true, false, false, VirtualKey.G, (args) => ShowGoToControl()),
                new KeyboardCommand<KeyRoutedEventArgs>(false, true, false, VirtualKey.P, (args) => { if (FileTypeUtility.IsPreviewSupported(FileType)) ShowHideContentPreview(); }),
                new KeyboardCommand<KeyRoutedEventArgs>(false, true, false, VirtualKey.D, (args) => ShowHideSideBySideDiffViewer()),
                new KeyboardCommand<KeyRoutedEventArgs>(VirtualKey.F3, async (args) =>
                {
                    await InitiateFindAndReplaceAsync(new FindAndReplaceEventArgs(_lastSearchContext, string.Empty,
                        FindAndReplaceMode.FindOnly, SearchDirection.Next), true);
                }),
                new KeyboardCommand<KeyRoutedEventArgs>(false, false, true, VirtualKey.F3, async (args) =>
                {
                    await InitiateFindAndReplaceAsync(new FindAndReplaceEventArgs(_lastSearchContext, string.Empty,
                        FindAndReplaceMode.FindOnly, SearchDirection.Previous), true);
                }),
                new KeyboardCommand<KeyRoutedEventArgs>(VirtualKey.Escape, (args) => { OnEscapeKeyDown(); }, shouldHandle: false, shouldSwallow: true)
            });
        }

        public void Init(TextFile textFile, StorageFile file, bool resetLastSavedSnapshot = true, bool clearUndoQueue = true, bool isModified = false, bool resetText = true)
        {
            _loaded = false;
            if (_chunkedDocument != null && !ReferenceEquals(_chunkedDocument, textFile.ChunkedDocument))
            {
                ChunkedTextEditorView.Reset();
                _chunkedDocument.Dispose();
            }
            _chunkedDocument = textFile.ChunkedDocument;
            EditingFile = file;
            RequestedEncoding = null;
            RequestedLineEnding = null;
            if (IsChunkedDocument)
            {
                TextEditorCore.Visibility = Visibility.Collapsed;
                ChunkedTextEditorView.Visibility = Visibility.Visible;
                if (resetLastSavedSnapshot)
                {
                    LastSavedSnapshot = textFile;
                }
                IsModified = isModified;
                _loaded = true;
                return;
            }

            TextEditorCore.Visibility = Visibility.Visible;
            ChunkedTextEditorView.Visibility = Visibility.Collapsed;
            if (resetText)
            {
                TextEditorCore.SetText(textFile.Content);
            }
            if (resetLastSavedSnapshot)
            {
                textFile.Content = TextEditorCore.GetText();
                LastSavedSnapshot = textFile;
            }
            if (clearUndoQueue)
            {
                TextEditorCore.ClearUndoQueue();
            }
            IsModified = isModified;
            _loaded = true;
        }

        public async Task InitializeChunkedDocumentAsync()
        {
            if (IsChunkedDocument)
            {
                await ChunkedTextEditorView.InitializeAsync(_chunkedDocument, GetLineEnding(), TextEditorCore);
            }
        }

        public async Task ReloadFromEditingFileAsync(Encoding encoding = null)
        {
            if (EditingFile != null)
            {
                if (IsChunkedDocument)
                {
                    await _chunkedFileOperation.WaitAsync();
                    try
                    {
                        if (_chunkedDocument == null) return;
                        ChunkedTextEditorView.SetReadOnly(true);
                        ChunkedTextEditorView.CancelSearch();
                        var file = EditingFile;
                        var resolvedEncoding = await FileSystemUtility.GetEncodingForChunkedDocumentAsync(file, encoding);
                        var document = await ChunkedTextDocument.CreateAsync(file, resolvedEncoding);
                        TextFile chunkedTextFile;
                        try
                        {
                            var firstChunk = await document.GetChunkAsync(0);
                            var properties = await file.GetBasicPropertiesAsync();
                            chunkedTextFile = new TextFile(string.Empty, resolvedEncoding,
                                LineEndingUtility.GetLineEndingTypeFromText(firstChunk), properties.DateModified.ToFileTime())
                            {
                                ChunkedDocument = document
                            };
                        }
                        catch
                        {
                            document.Dispose();
                            throw;
                        }
                        if (_chunkedDocument == null)
                        {
                            document.Dispose();
                            return;
                        }
                        Init(chunkedTextFile, file, clearUndoQueue: false);
                        await InitializeChunkedDocumentAsync();
                    }
                    finally
                    {
                        ChunkedTextEditorView.SetReadOnly(false);
                        _chunkedFileOperation.Release();
                    }
                    LineEndingChanged?.Invoke(this, EventArgs.Empty);
                    EncodingChanged?.Invoke(this, EventArgs.Empty);
                    FileModificationState = FileModificationState.Untouched;
                    StartCheckingFileStatusPeriodically();
                    HideGoToControl();
                    FileReloaded?.Invoke(this, EventArgs.Empty);
                    return;
                }

                var textFile = await FileSystemUtility.ReadFileAsync(EditingFile, encoding);
                Init(textFile, EditingFile, clearUndoQueue: false);
                LineEndingChanged?.Invoke(this, EventArgs.Empty);
                EncodingChanged?.Invoke(this, EventArgs.Empty);
                StartCheckingFileStatusPeriodically();
                CloseSideBySideDiffViewer();
                HideGoToControl();
                FileReloaded?.Invoke(this, EventArgs.Empty);
                AnalyticsService.TrackEvent(encoding == null ? "OnFileReloaded" : "OnFileReopenedWithEncoding");
            }
        }

        public void ResetEditorState(TextEditorStateMetaData metadata, string newText = null)
        {
            if (!string.IsNullOrEmpty(metadata.RequestedEncoding))
            {
                TryChangeEncoding(EncodingUtility.GetEncodingByName(metadata.RequestedEncoding));
            }

            if (!string.IsNullOrEmpty(metadata.RequestedLineEnding))
            {
                TryChangeLineEnding(LineEndingUtility.GetLineEndingByName(metadata.RequestedLineEnding));
            }

            if (newText != null)
            {
                TextEditorCore.SetText(newText);
            }

            TextEditorCore.TextWrapping = metadata.WrapWord ? TextWrapping.Wrap : TextWrapping.NoWrap;
            TextEditorCore.FontSize = metadata.FontZoomFactor * AppSettingsService.EditorFontSize;
            TextEditorCore.SetTextSelectionPosition(metadata.SelectionStartPosition, metadata.SelectionEndPosition);
            TextEditorCore.SetScrollViewerInitPosition(metadata.ScrollViewerHorizontalOffset, metadata.ScrollViewerVerticalOffset);
            TextEditorCore.ClearUndoQueue();
        }

        public async void RevertAllChanges()
        {
            if (IsChunkedDocument)
            {
                await _chunkedFileOperation.WaitAsync();
                try
                {
                    if (_chunkedDocument == null) return;
                    ChunkedTextEditorView.SetReadOnly(true);
                    ChunkedTextEditorView.CancelSearch();
                    await _chunkedDocument.RevertChangesAsync();
                    await InitializeChunkedDocumentAsync();
                    IsModified = false;
                }
                catch (Exception ex)
                {
                    LoggingService.LogError($"[{nameof(TextEditor)}] {ex.Message}");
                    NotificationCenter.Instance.PostNotification(ex.Message, 2500);
                    return;
                }
                finally
                {
                    ChunkedTextEditorView.SetReadOnly(false);
                    _chunkedFileOperation.Release();
                }
            }
            else
            {
                Init(LastSavedSnapshot, EditingFile, clearUndoQueue: false);
            }
            ChangeReverted?.Invoke(this, EventArgs.Empty);
        }

        public bool TryChangeEncoding(Encoding encoding)
        {
            if (IsChunkedDocument) return false;
            if (encoding == null) return false;

            if (!EncodingUtility.Equals(LastSavedSnapshot.Encoding, encoding))
            {
                RequestedEncoding = encoding;
                IsModified = true;
                EncodingChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }

            if (RequestedEncoding != null && EncodingUtility.Equals(LastSavedSnapshot.Encoding, encoding))
            {
                RequestedEncoding = null;
                IsModified = !NoChangesSinceLastSaved();
                EncodingChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }
            return false;
        }

        public bool TryChangeLineEnding(LineEnding lineEnding)
        {
            if (IsChunkedDocument) return false;
            if (LastSavedSnapshot.LineEnding != lineEnding)
            {
                RequestedLineEnding = lineEnding;
                IsModified = true;
                LineEndingChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }

            if (RequestedLineEnding != null && LastSavedSnapshot.LineEnding == lineEnding)
            {
                RequestedLineEnding = null;
                IsModified = !NoChangesSinceLastSaved();
                LineEndingChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }
            return false;
        }

        public LineEnding GetLineEnding()
        {
            return RequestedLineEnding ?? LastSavedSnapshot.LineEnding;
        }

        public Encoding GetEncoding()
        {
            return RequestedEncoding ?? LastSavedSnapshot.Encoding;
        }

        private void OpenSplitView(IContentPreviewExtension extension)
        {
            SplitPanel.Content = extension;
            SplitPanelColumnDefinition.Width = new GridLength(1, GridUnitType.Star);
            SplitPanelColumnDefinition.MinWidth = 100.0f;
            SplitPanel.Visibility = Visibility.Visible;
            GridSplitter.Visibility = Visibility.Visible;
            AnalyticsService.TrackEvent("MarkdownContentPreview_Opened");
            _isContentPreviewPanelOpened = true;
        }

        private void CloseSplitView()
        {
            SplitPanelColumnDefinition.Width = new GridLength(0);
            EditorColumnDefinition.Width = new GridLength(1, GridUnitType.Star);
            SplitPanelColumnDefinition.MinWidth = 0.0f;
            SplitPanel.Visibility = Visibility.Collapsed;
            GridSplitter.Visibility = Visibility.Collapsed;
            TextEditorCore.ResetFocusAndScrollToPreviousPosition();
            _isContentPreviewPanelOpened = false;
        }

        public void ShowHideContentPreview()
        {
            if (IsChunkedDocument) return;
            if (_contentPreviewExtension == null)
            {
                _contentPreviewExtension = ExtensionProvider?.GetContentPreviewExtension(FileType);
                if (_contentPreviewExtension == null) return;
                _contentPreviewExtension.Bind(TextEditorCore);
            }

            if (SplitPanel == null) LoadSplitView();

            if (SplitPanel.Visibility == Visibility.Collapsed)
            {
                _contentPreviewExtension.IsExtensionEnabled = true;
                OpenSplitView(_contentPreviewExtension);
            }
            else
            {
                _contentPreviewExtension.IsExtensionEnabled = false;
                CloseSplitView();
            }
        }

        public void OpenSideBySideDiffViewer()
        {
            if (IsChunkedDocument) return;
            if (string.Equals(LastSavedSnapshot.Content, TextEditorCore.GetText())) return;
            if (Mode == TextEditorMode.DiffPreview) return;
            if (SideBySideDiffViewer == null) LoadSideBySideDiffViewer();
            Mode = TextEditorMode.DiffPreview;
            TextEditorCore.IsEnabled = false;
            EditorRowDefinition.Height = new GridLength(0);
            SideBySideDiffViewRowDefinition.Height = new GridLength(1, GridUnitType.Star);
            SideBySideDiffViewer.Visibility = Visibility.Visible;
            SideBySideDiffViewer.RenderDiff(LastSavedSnapshot.Content, TextEditorCore.GetText(), ThemeSettingsService.ThemeMode);
            SideBySideDiffViewer.Focus();
            AnalyticsService.TrackEvent("SideBySideDiffViewer_Opened");
        }

        public void CloseSideBySideDiffViewer()
        {
            if (Mode != TextEditorMode.DiffPreview) return;
            Mode = TextEditorMode.Editing;
            TextEditorCore.IsEnabled = true;
            EditorRowDefinition.Height = new GridLength(1, GridUnitType.Star);
            SideBySideDiffViewRowDefinition.Height = new GridLength(0);
            SideBySideDiffViewer.Visibility = Visibility.Collapsed;
            SideBySideDiffViewer.StopRenderingAndClearCache();
            TextEditorCore.ResetFocusAndScrollToPreviousPosition();
        }

        private void ShowHideSideBySideDiffViewer()
        {
            if (Mode != TextEditorMode.DiffPreview)
            {
                OpenSideBySideDiffViewer();
            }
            else
            {
                CloseSideBySideDiffViewer();
            }
        }

        /// <summary>
        /// Returns 1-based indexing values
        /// </summary>
        public void GetLineColumnSelection(
            out int startLine,
            out int endLine,
            out int startColumn,
            out int endColumn,
            out int selected,
            out int lineCount)
        {
            if (IsChunkedDocument)
            {
                ChunkedTextEditorView.GetLineColumnSelection(out startLine, out endLine,
                    out startColumn, out endColumn, out selected, out lineCount);
                return;
            }
            TextEditorCore.GetLineColumnSelection(
                out startLine,
                out endLine,
                out startColumn,
                out endColumn,
                out selected,
                out lineCount,
                GetLineEnding());
        }

        public double GetFontZoomFactor()
        {
            return TextEditorCore.GetFontZoomFactor();
        }

        public void SetFontZoomFactor(double fontZoomFactor)
        {
            TextEditorCore.SetFontZoomFactor(fontZoomFactor);
        }

        public bool IsEditorEnabled()
        {
            return IsChunkedDocument || TextEditorCore.IsEnabled;
        }

        public async Task SaveContentToFileAndUpdateEditorStateAsync(StorageFile file)
        {
            if (Mode == TextEditorMode.DiffPreview) CloseSideBySideDiffViewer();
            var wasChunked = IsChunkedDocument;
            var line = 1;
            var column = 1;
            if (wasChunked) await _chunkedFileOperation.WaitAsync();
            try
            {
                if (wasChunked)
                {
                    if (_chunkedDocument == null) throw new ObjectDisposedException(nameof(TextEditor));
                    ChunkedTextEditorView.SetReadOnly(true);
                    ChunkedTextEditorView.CancelSearch();
                    ChunkedTextEditorView.GetLineColumnSelection(out line, out _, out column, out _, out _, out _);
                }
                var textFile = await SaveContentToFileAsync(file);
                if (wasChunked)
                {
                    if (_chunkedDocument == null)
                    {
                        textFile.ChunkedDocument.Dispose();
                        return;
                    }
                    file = textFile.ChunkedDocument.SourceFile;
                }
                FileModificationState = FileModificationState.Untouched;
                Init(textFile, file, clearUndoQueue: false, resetText: false);
                if (wasChunked)
                {
                    await InitializeChunkedDocumentAsync();
                    await ChunkedTextEditorView.GoToAsync(line, column, focus: false);
                }
                FileSaved?.Invoke(this, EventArgs.Empty);
                StartCheckingFileStatusPeriodically();
            }
            finally
            {
                if (wasChunked)
                {
                    ChunkedTextEditorView.SetReadOnly(false);
                    _chunkedFileOperation.Release();
                }
            }
        }

        private async Task<TextFile> SaveContentToFileAsync(StorageFile file)
        {
            if (IsChunkedDocument)
            {
                var document = _chunkedDocument;
                var chunkedEncoding = RequestedEncoding ?? document.Encoding;
                await SaveChunkedDocumentAsync(document, file);
                var savedFile = await StorageFile.GetFileFromPathAsync(file.Path);
                var modifiedTime = await FileSystemUtility.GetDateModifiedAsync(savedFile);
                return new TextFile(string.Empty, chunkedEncoding, LastSavedSnapshot.LineEnding, modifiedTime)
                {
                    ChunkedDocument = await ChunkedTextDocument.CreateAsync(savedFile, chunkedEncoding)
                };
            }

            var text = TextEditorCore.GetText();
            var encoding = RequestedEncoding ?? LastSavedSnapshot.Encoding;
            var lineEnding = RequestedLineEnding ?? LastSavedSnapshot.LineEnding;
            await FileSystemUtility.WriteTextToFileAsync(file, LineEndingUtility.ApplyLineEnding(text, lineEnding), encoding); // Will throw if not succeeded
            var newFileModifiedTime = await FileSystemUtility.GetDateModifiedAsync(file);
            return new TextFile(text, encoding, lineEnding, newFileModifiedTime);
        }

        private static async Task SaveChunkedDocumentAsync(ChunkedTextDocument document, StorageFile file)
        {
            if (!string.Equals(document.SourceFile.Path, file.Path, StringComparison.OrdinalIgnoreCase))
            {
                await document.SaveAsAsync(file);
                return;
            }

            var folderPath = System.IO.Path.GetDirectoryName(file.Path);
            var folder = await StorageFolder.GetFolderFromPathAsync(folderPath);
            var temporaryFile = await folder.CreateFileAsync($".{file.Name}.{Guid.NewGuid():N}.tmp", CreationCollisionOption.FailIfExists);
            try
            {
                await document.SaveAsAsync(temporaryFile);
                await temporaryFile.MoveAndReplaceAsync(file);
            }
            catch
            {
                try { await temporaryFile.DeleteAsync(); } catch { }
                throw;
            }
        }

        public string GetContentForSharing()
        {
            if (IsChunkedDocument) return string.Empty;
            return TextEditorCore.Document.Selection.StartPosition == TextEditorCore.Document.Selection.EndPosition ?
                TextEditorCore.GetText() :
                TextEditorCore.Document.Selection.Text;
        }

        public void TypeText(string text)
        {
            if (IsChunkedDocument)
            {
                ChunkedTextEditorView.TypeText(text);
                return;
            }
            if (TextEditorCore.IsEnabled)
            {
                TextEditorCore.Document.Selection.TypeText(text);
            }
        }

        public void Focus()
        {
            if (Mode == TextEditorMode.DiffPreview)
            {
                SideBySideDiffViewer.Focus();
            }
            else if (Mode == TextEditorMode.Editing)
            {
                if (IsChunkedDocument)
                {
                    ChunkedTextEditorView.FocusEditor();
                }
                else
                {
                    TextEditorCore.ResetFocusAndScrollToPreviousPosition();
                }
            }
        }

        public FlyoutBase GetContextFlyout()
        {
            return TextEditorCore.ContextFlyout;
        }

        public void CopyTextToWindowsClipboard(TextControlCopyingToClipboardEventArgs args)
        {
            if (args != null)
            {
                args.Handled = true;
            }

            if (AppSettingsService.IsSmartCopyEnabled)
            {
                TextEditorCore.SmartlyTrimTextSelection();
            }

            CopyTextToWindowsClipboardInternal(true);
        }

        public void CutSelectedTextToWindowsClipboard(TextControlCuttingToClipboardEventArgs args)
        {
            if (args != null)
            {
                args.Handled = true;
            }

            CopyTextToWindowsClipboardInternal(false);
            TextEditorCore.Document.Selection.SetText(TextSetOptions.None, string.Empty);
        }

        private void CopyTextToWindowsClipboardInternal(bool clearLineSelection)
        {
            try
            {
                DataPackage dataPackage = new DataPackage { RequestedOperation = DataPackageOperation.Copy };

                // Selection.Length can be negative when user selecting text from right to left
                var isTextSelected = TextEditorCore.Document.Selection.Length != 0;
                var cursorPosition = TextEditorCore.Document.Selection.StartPosition;

                if (!isTextSelected)
                {
                    TextEditorCore.Document.Selection.Expand(TextRangeUnit.Paragraph);
                }

                var text = LineEndingUtility.ApplyLineEnding(TextEditorCore.Document.Selection.Text, GetLineEnding());
                dataPackage.SetText(text);

                if (clearLineSelection && !isTextSelected)
                {
                    TextEditorCore.Document.Selection.SetRange(cursorPosition, cursorPosition);
                }

                Clipboard.SetContentWithOptions(dataPackage, new ClipboardContentOptions() { IsAllowedInHistory = true, IsRoamable = true });
                Clipboard.Flush(); // This method allows the content to remain available after the application shuts down.
            }
            catch (Exception ex)
            {
                LoggingService.LogError($"[{nameof(TextEditor)}] Failed to copy plain text to Windows clipboard: {ex.Message}");
            }
        }

        public bool NoChangesSinceLastSaved(bool compareTextOnly = false)
        {
            if (!_loaded) return true;

            if (IsChunkedDocument)
            {
                return !_chunkedDocument.HasUnsavedChanges &&
                       (compareTextOnly || (RequestedLineEnding == null && RequestedEncoding == null));
            }

            if (!compareTextOnly)
            {
                if (RequestedLineEnding != null)
                {
                    return false;
                }

                if (RequestedEncoding != null)
                {
                    return false;
                }
            }

            return string.Equals(LastSavedSnapshot.Content, TextEditorCore.GetText());
        }

        private void OnEscapeKeyDown()
        {
            if (_isContentPreviewPanelOpened)
            {
                _contentPreviewExtension.IsExtensionEnabled = false;
                CloseSplitView();
            }
            else if (FindAndReplacePlaceholder != null && FindAndReplacePlaceholder.Visibility == Visibility.Visible)
            {
                HideFindAndReplaceControl();
                FocusEditorInput();
            }
            else if (GoToPlaceholder != null && GoToPlaceholder.Visibility == Visibility.Visible)
            {
                HideGoToControl();
                FocusEditorInput();
            }
        }

        private void LoadSplitView()
        {
            FindName("SplitPanel");
            FindName("GridSplitter");
            SplitPanel.Visibility = Visibility.Collapsed;
            GridSplitter.Visibility = Visibility.Collapsed;
            SplitPanel.KeyDown += SplitPanel_OnKeyDown;
        }

        private void LoadSideBySideDiffViewer()
        {
            FindName("SideBySideDiffViewer");
            SideBySideDiffViewer.Visibility = Visibility.Collapsed;
            SideBySideDiffViewer.OnCloseEvent += SideBySideDiffViewer_OnCloseEvent;
        }

        private void SideBySideDiffViewer_OnCloseEvent(object sender, EventArgs e)
        {
            CloseSideBySideDiffViewer();
        }

        private void SplitPanel_OnKeyDown(object sender, KeyRoutedEventArgs e)
        {
            var result = _keyboardCommandHandler.Handle(e);
            if (result.ShouldHandle)
            {
                e.Handled = true;
            }
        }

        private void TextEditorCore_OnSelectionChanged(object sender, RoutedEventArgs e)
        {
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ChunkedTextEditorView_OnSelectionChanged(object sender, EventArgs e)
        {
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ChunkedTextEditorView_OnTextChanging(object sender, EventArgs e)
        {
            if (!_loaded) return;
            IsModified = true;
            TextChanging?.Invoke(this, EventArgs.Empty);
        }

        private void TextEditorCore_OnFontZoomFactorChanged(object sender, double e)
        {
            FontZoomFactorChanged?.Invoke(this, EventArgs.Empty);
        }

        private void TextEditorCore_OnFontSizeChanged(object sender, double e)
        {
            if (IsChunkedDocument) ChunkedTextEditorView.UpdateAppearance();
        }

        private void TextEditorCore_OnRenderingSettingsChanged(object sender, EventArgs e)
        {
            if (!IsChunkedDocument) return;
            ChunkedTextEditorView.SetLineNumbers(TextEditorCore.DisplayLineNumbers);
            ChunkedTextEditorView.SetLineHighlighter(TextEditorCore.DisplayLineHighlighter);
        }

        private void TextEditorCore_OnTextWrappingChanged(object sender, TextWrapping e)
        {
            if (IsChunkedDocument) ChunkedTextEditorView.UpdateAppearance();
        }

        private void TextEditorCore_OnKeyDown(object sender, KeyRoutedEventArgs e)
        {
            var ctrl = Window.Current.CoreWindow.GetKeyState(VirtualKey.Control);
            var alt = Window.Current.CoreWindow.GetKeyState(VirtualKey.Menu);

            if (FindAndReplacePlaceholder?.Visibility == Visibility.Visible && !ctrl.HasFlag(CoreVirtualKeyStates.Down) && !alt.HasFlag(CoreVirtualKeyStates.Down))
            {
                if (e.Key == VirtualKey.F3)
                {
                    return;
                }
            }

            var result = _keyboardCommandHandler.Handle(e);
            if (result.ShouldHandle)
            {
                e.Handled = true;
            }
        }

        private void TextEditorCore_OnTextChanging(RichEditBox textEditor, RichEditBoxTextChangingEventArgs args)
        {
            if (!args.IsContentChanging || !_loaded) return;
            if (IsModified)
            {
                IsModified = !NoChangesSinceLastSaved();
            }
            else
            {
                IsModified = !NoChangesSinceLastSaved(compareTextOnly: true);
            }
            TextChanging?.Invoke(this, EventArgs.Empty);

            GoToPlaceholder?.Dismiss();
        }

        private void TextEditorCore_CopyTextToWindowsClipboardRequested(object sender, TextControlCopyingToClipboardEventArgs e)
        {
            CopyTextToWindowsClipboard(e);
        }

        private void TextEditorCore_CutSelectedTextToWindowsClipboardRequested(object sender, TextControlCuttingToClipboardEventArgs e)
        {
            CutSelectedTextToWindowsClipboard(e);
        }

        private void FindAndReplaceControl_OnToggleReplaceModeButtonClicked(object sender, bool showReplaceBar)
        {
            ShowFindAndReplaceControl(showReplaceBar);
        }

        public void ShowFindAndReplaceControl(bool showReplaceBar)
        {
            if (!IsEditorEnabled() || Mode != TextEditorMode.Editing)
            {
                return;
            }

            GoToPlaceholder?.Dismiss();

            if (FindAndReplacePlaceholder == null)
            {
                FindName("FindAndReplacePlaceholder"); // Lazy loading
            }

            var findAndReplace = (FindAndReplaceControl)FindAndReplacePlaceholder.Content;

            if (findAndReplace == null) return;

            FindAndReplacePlaceholder.Height = findAndReplace.GetHeight(showReplaceBar);
            findAndReplace.ShowReplaceBar(showReplaceBar);

            if (FindAndReplacePlaceholder.Visibility == Visibility.Collapsed)
            {
                FindAndReplacePlaceholder.Show();
            }

            var searchText = IsChunkedDocument ? ChunkedTextEditorView.GetSearchString() : TextEditorCore.GetSearchString();
            findAndReplace.Focus(searchText, FindAndReplaceMode.FindOnly);
        }

        public void HideFindAndReplaceControl()
        {
            FindAndReplacePlaceholder?.Dismiss();
        }

        private async void FindAndReplaceControl_OnFindAndReplaceButtonClicked(object sender, FindAndReplaceEventArgs e)
        {
            if (!IsChunkedDocument) TextEditorCore.Focus(FocusState.Programmatic);
            var found = await InitiateFindAndReplaceAsync(e, sender is Button);

            // In case user hit "enter" key in search box instead of clicking on search button or hit F3
            // We should re-focus on FindAndReplaceControl to make the next search "flows"
            if (!(sender is Button))
            {
                if (found)
                {
                    // Wait for layout to refresh (ScrollViewer scroll to the found text) before focusing
                    await Task.Delay(10);
                }
                if (FindAndReplacePlaceholder?.Visibility == Visibility.Visible)
                    FindAndReplaceControl.Focus(string.Empty, e.FindAndReplaceMode);
            }
        }

        private async Task<bool> InitiateFindAndReplaceAsync(FindAndReplaceEventArgs request, bool focusResult)
        {
            if (string.IsNullOrEmpty(request.SearchContext.SearchText)) return false;
            if (FindAndReplacePlaceholder?.Visibility == Visibility.Visible)
                _lastSearchContext = request.SearchContext;

            bool found;
            bool regexError;
            if (IsChunkedDocument)
            {
                try
                {
                    var result = await ChunkedTextEditorView.SearchAsync(request, focusResult);
                    if (result.Superseded) return false;
                    found = result.Match.HasValue;
                    regexError = result.RegexError;
                }
                catch (Exception ex)
                {
                    LoggingService.LogError($"[{nameof(TextEditor)}] {ex.Message}");
                    NotificationCenter.Instance.PostNotification(ex.Message, 2500);
                    return false;
                }
            }
            else
            {
                var context = request.SearchContext;
                var next = request.SearchDirection == SearchDirection.Next;
                switch (request.FindAndReplaceMode)
                {
                    case FindAndReplaceMode.FindOnly:
                        found = next ? TextEditorCore.TryFindNextAndSelect(context, false, out regexError)
                            : TextEditorCore.TryFindPreviousAndSelect(context, false, out regexError);
                        break;
                    case FindAndReplaceMode.Replace:
                        found = next ? TextEditorCore.TryFindNextAndReplace(context, request.ReplaceText, out regexError)
                            : TextEditorCore.TryFindPreviousAndReplace(context, request.ReplaceText, out regexError);
                        break;
                    default:
                        found = TextEditorCore.TryFindAndReplaceAll(context, request.ReplaceText, out regexError);
                        break;
                }
            }

            if (!found || regexError)
                NotificationCenter.Instance.PostNotification(_resourceLoader.GetString(
                    regexError ? "FindAndReplace_NotificationMsg_InvalidRegex" : "FindAndReplace_NotificationMsg_NotFound"), 1500);
            return found && !regexError;
        }

        private void FindAndReplacePlaceholder_Closed(object sender, InAppNotificationClosedEventArgs e)
        {
            FindAndReplacePlaceholder.Visibility = Visibility.Collapsed;
        }

        private void FindAndReplaceControl_OnDismissKeyDown(object sender, RoutedEventArgs e)
        {
            FindAndReplacePlaceholder?.Dismiss();
            FocusEditorInput();
        }

        public void ShowGoToControl()
        {
            if (!IsEditorEnabled() || Mode != TextEditorMode.Editing) return;

            FindAndReplacePlaceholder?.Dismiss();

            if (GoToPlaceholder == null)
                FindName("GoToPlaceholder"); // Lazy loading

            var goToControl = (GoToControl)GoToPlaceholder.Content;

            if (goToControl == null) return;

            GoToPlaceholder.Height = goToControl.GetHeight();

            if (GoToPlaceholder.Visibility == Visibility.Collapsed)
                GoToPlaceholder.Show();

            GetLineColumnSelection(out var startLine, out _, out _, out _, out _, out var lineCount);
            goToControl.SetLineData(startLine, lineCount);
            goToControl.Focus();
        }

        public void HideGoToControl()
        {
            GoToPlaceholder?.Dismiss();
        }

        private async void GoToControl_OnGoToButtonClicked(object sender, GoToEventArgs e)
        {
            var found = false;

            try
            {
                if (int.TryParse(e.SearchLine, out var line))
                    found = IsChunkedDocument ? await ChunkedTextEditorView.GoToAsync(line) : TextEditorCore.GoTo(line);
            }
            catch (Exception ex)
            {
                LoggingService.LogError($"[{nameof(TextEditor)}] {ex.Message}");
            }

            if (GoToPlaceholder?.Visibility != Visibility.Visible) return;
            if (!found)
            {
                GoToControl.Focus();
                NotificationCenter.Instance.PostNotification(_resourceLoader.GetString("FindAndReplace_NotificationMsg_NotFound"), 1500);
            }
            else
            {
                HideGoToControl();
                if (!IsChunkedDocument) TextEditorCore.Focus(FocusState.Programmatic);
            }
        }

        private void GoToPlaceholder_Closed(object sender, InAppNotificationClosedEventArgs e)
        {
            GoToPlaceholder.Visibility = Visibility.Collapsed;
        }

        private void GoToControl_OnDismissKeyDown(object sender, RoutedEventArgs e)
        {
            GoToPlaceholder.Dismiss();
            FocusEditorInput();
        }

        private void FocusEditorInput()
        {
            if (IsChunkedDocument) ChunkedTextEditorView.FocusEditor();
            else TextEditorCore.Focus(FocusState.Programmatic);
        }
    }
}
