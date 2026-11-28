namespace Notepads.Controls.TextEditor
{
    using System;
    using System.Collections.Generic;
    using System.ComponentModel;
    using System.Linq;
    using System.Threading;
    using System.Threading.Tasks;
    using Windows.Foundation;
    using Windows.System;
    using Windows.UI.Core;
    using Windows.UI.Text;
    using Windows.UI.Xaml;
    using Windows.UI.Xaml.Controls;
    using Windows.UI.Xaml.Input;
    using Windows.UI.Xaml.Media;
    using Notepads.Controls.FindAndReplace;
    using Notepads.Services;
    using Notepads.Utilities;
    using static Notepads.Utilities.ChunkedTextDocument;

    public sealed partial class ChunkedTextEditorView : UserControl, IDisposable
    {
        private readonly Dictionary<int, RichEditBox> _realizedEditors = new Dictionary<int, RichEditBox>();
        private ChunkedTextDocument _document;
        private ChunkItem[] _items = Array.Empty<ChunkItem>();
        private int[] _lineStarts = { 0 };
        private ScrollViewer _viewport;
        private RichEditBox _activeEditor;
        private TextEditorCore _appearance;
        private LineEnding _lineEnding;
        private TextMatch _selection;
        private SearchContext _previousSearch;
        private CancellationTokenSource _searchCancellation;
        private bool _settingEditor;
        private bool _revealPending;
        private bool _focusOnReveal;
        private bool _displayLineNumbers;
        private bool _displayLineHighlighter;
        private bool _readOnly;
        private bool _replacing;
        private double _estimatedLineHeight;

        public event EventHandler TextChanging;
        public event EventHandler SelectionChanged;

        public ChunkedTextEditorView()
        {
            InitializeComponent();
        }

        public async Task InitializeAsync(ChunkedTextDocument document, LineEnding lineEnding, TextEditorCore appearance)
        {
            Reset();
            _document = document;
            _lineEnding = lineEnding;
            _appearance = appearance;
            _displayLineNumbers = appearance.DisplayLineNumbers;
            _displayLineHighlighter = appearance.DisplayLineHighlighter;
            var items = new ChunkItem[document.ChunkCount];
            for (var index = 0; index < items.Length; index++)
                items[index] = new ChunkItem(index, document.GetChunkInfo(index).LineBreaks);
            _items = items;
            _lineStarts = new int[items.Length + 1];
            UpdateLineStarts(0);
            UpdateAppearance();

            var first = await document.GetChunkAsync(0);
            if (!ReferenceEquals(items, _items)) return;
            SetChunkText(items[0], first);
            ChunkList.ItemsSource = items;
        }

        public void SetLineNumbers(bool value)
        {
            _displayLineNumbers = value;
            UpdateAppearance();
        }

        public void SetLineHighlighter(bool value)
        {
            _displayLineHighlighter = value;
            foreach (var editor in _realizedEditors.Values) UpdateCurrentLine(editor);
        }

        public void SetReadOnly(bool value)
        {
            _readOnly = value;
            UpdateReadOnlyState();
        }

        private void UpdateReadOnlyState()
        {
            foreach (var pair in _realizedEditors)
                pair.Value.IsReadOnly = _readOnly || _replacing || _items[pair.Key].Text == null;
        }

        public void UpdateAppearance()
        {
            if (_appearance == null) return;
            var wrap = _appearance.TextWrapping != TextWrapping.NoWrap;
            ScrollViewer.SetHorizontalScrollMode(ChunkList, wrap ? ScrollMode.Disabled : ScrollMode.Enabled);
            ScrollViewer.SetHorizontalScrollBarVisibility(ChunkList, wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
            if (_viewport?.Content is ItemsPresenter presenter) presenter.MinWidth = 0;
            _estimatedLineHeight = _appearance.FontSize * 4 / 3;
            foreach (var item in _items)
            {
                item.MeasuredHeight = 0;
                if (item.Text == null) SetPlaceholder(item);
            }
            foreach (var editor in _realizedEditors.Values)
            {
                ApplyAppearance(editor);
                UpdateLineNumbers(editor);
                UpdateCurrentLine(editor);
            }
        }

        internal async Task<SearchResult> SearchAsync(FindAndReplaceEventArgs request, bool focusResult)
        {
            var document = _document;
            if (document == null || _searchCancellation != null || _readOnly)
                return new SearchResult { Superseded = true };

            var cancellation = new CancellationTokenSource();
            _searchCancellation = cancellation;
            var selection = _selection;
            var context = request.SearchContext;
            var findOnly = request.FindAndReplaceMode == FindAndReplaceMode.FindOnly;
            _replacing = !findOnly;
            if (_replacing) UpdateReadOnlyState();
            var skipEmpty = selection.IsEmpty && _previousSearch?.SearchText == context.SearchText &&
                _previousSearch.UseRegex == context.UseRegex && _previousSearch.MatchCase == context.MatchCase;
            try
            {
                var result = await document.SearchAsync(request, selection, _lineEnding, findOnly, skipEmpty, cancellation.Token);
                if (!ReferenceEquals(document, _document)) return new SearchResult { Superseded = true };
                if (result.Superseded || result.RegexError || !result.Match.HasValue) return result;

                if (result.Changes.Count > 0)
                {
                    var firstChanged = _items.Length;
                    var visibleItemsChanged = false;
                    foreach (var pair in result.Changes)
                    {
                        var item = _items[pair.Key];
                        item.LoadCancellation?.Cancel();
                        item.LineBreaks = CountLineBreaks(pair.Value);
                        firstChanged = Math.Min(firstChanged, pair.Key);
                        var isEmpty = pair.Value.Length == 0 && item.Index + 1 < _items.Length;
                        if (isEmpty != item.IsEmpty)
                        {
                            item.IsEmpty = isEmpty;
                            visibleItemsChanged = true;
                        }
                        if (_realizedEditors.ContainsKey(pair.Key) || item.Text != null) SetChunkText(item, pair.Value);
                        else SetPlaceholder(item);
                    }
                    UpdateLineStarts(firstChanged);
                    if (visibleItemsChanged) ChunkList.ItemsSource = _items.Where(item => !item.IsEmpty).ToArray();
                    else foreach (var editor in _realizedEditors.Values) UpdateLineNumbers(editor);
                    TextChanging?.Invoke(this, EventArgs.Empty);
                }

                if (request.FindAndReplaceMode == FindAndReplaceMode.ReplaceAll)
                {
                    var position = result.Match.Value.Start;
                    var offset = result.Changes.TryGetValue(position.Chunk, out var text) ? Math.Min(position.Offset, text.Length) : position.Offset;
                    Navigate(new TextPosition(position.Chunk, offset), focusResult);
                    return result;
                }
                if (!findOnly)
                {
                    var caret = request.SearchDirection == SearchDirection.Next
                        ? result.CaretAfterReplace : result.Match.Value.Start;
                    var nextRequest = new FindAndReplaceEventArgs(context, null, FindAndReplaceMode.FindOnly, request.SearchDirection);
                    var afterReplace = new TextMatch(caret, caret);
                    Navigate(afterReplace, focusResult);
                    var next = await document.SearchAsync(nextRequest, afterReplace, _lineEnding,
                        false, result.Match.Value.IsEmpty && result.Changes.Count == 0, cancellation.Token);
                    if (!ReferenceEquals(document, _document) || next.Superseded || !next.Match.HasValue) return result;
                    SelectSearchMatch(next.Match.Value, context, focusResult);
                    return result;
                }

                SelectSearchMatch(result.Match.Value, context, focusResult);
                return result;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return new SearchResult { Superseded = true };
            }
            catch (ObjectDisposedException) when (!ReferenceEquals(document, _document))
            {
                return new SearchResult { Superseded = true };
            }
            finally
            {
                if (ReferenceEquals(_searchCancellation, cancellation))
                {
                    _searchCancellation = null;
                    _replacing = false;
                    if (!findOnly) UpdateReadOnlyState();
                }
                cancellation.Dispose();
            }
        }

        public void CancelSearch() => _searchCancellation?.Cancel();

        public string GetSearchString()
        {
            if (_activeEditor == null) return string.Empty;
            var selected = _activeEditor.Document.Selection.Text.Trim();
            if (selected.IndexOfAny(new[] { '\r', '\n' }) >= 0) return string.Empty;
            if (selected.Length > 0) return selected;
            if (!(_activeEditor.DataContext is ChunkItem item) || item.DisplayText == null) return string.Empty;
            var text = item.DisplayText;
            var start = Math.Min(_activeEditor.Document.Selection.StartPosition, text.Length);
            var end = start;
            while (start > 0 && char.IsLetterOrDigit(text[start - 1])) start--;
            while (end < text.Length && char.IsLetterOrDigit(text[end])) end++;
            return text.Substring(start, end - start);
        }

        public void TypeText(string text)
        {
            if (_activeEditor == null || _readOnly || _replacing || string.IsNullOrEmpty(text)) return;
            var selection = _activeEditor.Document.Selection;
            selection.TypeText(text);
        }

        public void FocusEditor()
        {
            if (_activeEditor?.Visibility == Visibility.Visible) _activeEditor.Focus(FocusState.Programmatic);
            else if (_realizedEditors.TryGetValue(_selection.Start.Chunk, out var editor) && editor.Visibility == Visibility.Visible)
                editor.Focus(FocusState.Programmatic);
            else
            {
                foreach (var box in _realizedEditors.Values)
                {
                    if (box.Visibility == Visibility.Visible && box.Parent != null &&
                        box.DataContext is ChunkItem item && item.Text != null)
                    {
                        var top = box.TransformToVisual(this).TransformPoint(new Point()).Y;
                        if (top < ActualHeight && top + box.ActualHeight > 0 && box.Focus(FocusState.Programmatic)) return;
                    }
                }
                Navigate(_selection, true);
            }
        }

        public async Task<bool> GoToAsync(int line, int column = 1, bool focus = true)
        {
            var document = _document;
            if (document == null || line < 1 || line > _lineStarts[_items.Length] + 1) return false;
            var target = line - 1;
            var low = 0;
            var high = _items.Length - 1;
            while (low < high)
            {
                var middle = low + (high - low) / 2;
                if (_lineStarts[middle + 1] > target) high = middle;
                else low = middle + 1;
            }
            var index = low;
            while (index > 0 && _lineStarts[index] == target && _items[index - 1].LineBreaks == 0) index--;
            var content = await document.GetChunkAsync(index);
            if (!ReferenceEquals(document, _document)) return false;
            var normalized = NormalizeLineEndings(content);
            var offset = 0;
            for (var current = _lineStarts[index]; current < target; current++)
            {
                var next = normalized.IndexOf('\n', offset);
                if (next < 0) return false;
                offset = next + 1;
            }
            var end = normalized.IndexOf('\n', offset);
            offset += Math.Min(column - 1, (end < 0 ? normalized.Length : end) - offset);
            Navigate(new TextPosition(index, GetRawOffset(content, offset)), focus);
            return true;
        }

        public void GetLineColumnSelection(out int startLine, out int endLine, out int startColumn, out int endColumn,
            out int selected, out int lineCount)
        {
            GetLineAndColumn(_selection.Start, out startLine, out startColumn);
            GetLineAndColumn(_selection.End, out endLine, out endColumn);
            selected = _selection.DisplayLength;
            lineCount = _lineStarts[_items.Length] + 1;
        }

        public void Reset()
        {
            CancelSearch();
            _searchCancellation = null;
            _replacing = false;
            _document = null;
            _selection = default;
            _revealPending = false;
            _previousSearch = null;
            _activeEditor = null;
            foreach (var item in _items) item.LoadCancellation?.Cancel();
            ChunkList.ItemsSource = null;
            if (_viewport?.Content is ItemsPresenter presenter) presenter.MinWidth = 0;
            _realizedEditors.Clear();
            _items = Array.Empty<ChunkItem>();
            _lineStarts = new int[1];
        }

        public void Dispose() => Reset();

        private void EditorView_SizeChanged(object sender, SizeChangedEventArgs args)
        {
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, args.NewSize.Width, args.NewSize.Height) };
        }

        private void EditorScrollViewer_Loaded(object sender, RoutedEventArgs args)
        {
            _viewport = (ScrollViewer)sender;
            if (_revealPending && _items.Length > 0)
                ChunkList.ScrollIntoView(_items[_selection.Start.Chunk]);
        }

        private void EditorScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs args)
        {
            // Retain the horizontal extent when virtualization recycles a wide chunk.
            var viewport = (ScrollViewer)sender;
            if (_document != null && _appearance.TextWrapping == TextWrapping.NoWrap && viewport.ViewportWidth > 0 &&
                viewport.Content is ItemsPresenter presenter &&
                viewport.ExtentWidth > Math.Max(viewport.ViewportWidth, presenter.MinWidth) + 1)
                presenter.MinWidth = viewport.ExtentWidth;
        }

        private void ChunkList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (!(args.Item is ChunkItem item)) return;
            if (args.InRecycleQueue)
            {
                item.LoadCancellation?.Cancel();
                item.LoadCancellation = null;
                if (_realizedEditors.TryGetValue(item.Index, out var editor))
                {
                    if (ReferenceEquals(_activeEditor, editor) && _selection.Start.Chunk == item.Index)
                    {
                        GetLineColumnSelection(out item.LastStartLine, out item.LastEndLine, out item.LastStartColumn,
                            out item.LastEndColumn, out _, out _);
                        _activeEditor = null;
                    }
                    _realizedEditors.Remove(item.Index);
                }
                item.Text = null;
                item.DisplayText = null;
                SetPlaceholder(item);
                return;
            }
            if (args.Phase == 0)
            {
                args.RegisterUpdateCallback(ChunkList_ContainerContentChanging);
                return;
            }
            if (FindChild<RichEditBox>(args.ItemContainer) is RichEditBox box && ReferenceEquals(box.DataContext, item))
                RealizeEditor(box, item);
        }

        private void ChunkEditor_Loaded(object sender, RoutedEventArgs args)
        {
            if (sender is RichEditBox editor && editor.DataContext is ChunkItem item) RealizeEditor(editor, item);
        }

        private async void RealizeEditor(RichEditBox editor, ChunkItem item)
        {
            var document = _document;
            if (document == null || item.Index >= _items.Length || !ReferenceEquals(item, _items[item.Index])) return;
            if (_realizedEditors.TryGetValue(item.Index, out var realized) && ReferenceEquals(realized, editor)) return;
            _realizedEditors[item.Index] = editor;
            ApplyAppearance(editor);
            if (item.Text != null)
            {
                ApplyChunkText(editor, item);
                return;
            }
            editor.IsReadOnly = true;
            editor.Visibility = Visibility.Visible;
            SetEditorText(editor, string.Empty);
            if ((editor.Parent as Grid)?.FindName("LineNumbers") is Canvas numbers) numbers.Children.Clear();
            var cancellation = new CancellationTokenSource();
            item.LoadCancellation = cancellation;
            try
            {
                var content = await document.GetChunkAsync(item.Index, cancellation.Token);
                if (!cancellation.IsCancellationRequested && ReferenceEquals(document, _document))
                    SetChunkText(item, content);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (!ReferenceEquals(document, _document)) { }
            catch (Exception ex)
            {
                if (cancellation.IsCancellationRequested || !ReferenceEquals(document, _document)) return;
                LoggingService.LogError($"[{nameof(ChunkedTextEditorView)}] {ex.Message}");
                SetEditorText(editor, ex.Message);
            }
            finally
            {
                if (ReferenceEquals(item.LoadCancellation, cancellation)) item.LoadCancellation = null;
                cancellation.Dispose();
            }
        }

        private void SetChunkText(ChunkItem item, string text)
        {
            item.Text = text;
            var display = NormalizeLineEndings(text);
            if (item.Index + 1 < _items.Length && display.EndsWith("\n", StringComparison.Ordinal))
                display = display.Substring(0, display.Length - 1);
            item.DisplayText = display;
            item.PlaceholderHeight = 0;
            if (_realizedEditors.TryGetValue(item.Index, out var editor) && ReferenceEquals(item, editor.DataContext))
                ApplyChunkText(editor, item);
        }

        private void ApplyChunkText(RichEditBox editor, ChunkItem item)
        {
            editor.Visibility = item.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
            SetEditorText(editor, item.DisplayText);
            editor.IsReadOnly = _readOnly || _replacing;
            if (_previousSearch != null || _revealPending) ApplySelection(editor, item);
            if (item.Index == _selection.Start.Chunk) QueueReveal();
        }

        private void SetEditorText(RichEditBox editor, string text)
        {
            _settingEditor = true;
            try
            {
                editor.Document.SetText(TextSetOptions.None, text.Replace('\n', '\r'));
                editor.Document.Selection.SetRange(0, 0);
                var undoLimit = editor.Document.UndoLimit;
                if (undoLimit != 0)
                {
                    editor.Document.UndoLimit = 0;
                    editor.Document.UndoLimit = undoLimit;
                }
            }
            finally
            {
                _settingEditor = false;
            }
        }

        private async void ChunkEditor_TextChanging(RichEditBox editor, RichEditBoxTextChangingEventArgs args)
        {
            if (_settingEditor || _document == null || _readOnly || _replacing || !args.IsContentChanging ||
                !ReferenceEquals(_activeEditor, editor) || !(editor.DataContext is ChunkItem item) || item.Text == null) return;
            editor.Document.GetText(TextGetOptions.None, out var value);
            if (value.EndsWith("\r", StringComparison.Ordinal)) value = value.Substring(0, value.Length - 1);
            var display = NormalizeLineEndings(value);
            var old = item.DisplayText;
            if (old == display) return;

            // Preserve original separators outside the edited range, including the
            // final separator shared with the next item.
            var prefix = 0;
            while (prefix < old.Length && prefix < display.Length && old[prefix] == display[prefix]) prefix++;
            var suffix = 0;
            while (suffix < old.Length - prefix && suffix < display.Length - prefix &&
                old[old.Length - suffix - 1] == display[display.Length - suffix - 1]) suffix++;
            var start = GetRawOffset(item.Text, prefix);
            var end = GetRawOffset(item.Text, old.Length - suffix);
            var inserted = LineEndingUtility.ApplyLineEnding(display.Substring(prefix, display.Length - prefix - suffix), _lineEnding);
            var text = item.Text.Substring(0, start) + inserted + item.Text.Substring(end);
            item.Text = text;
            item.DisplayText = display;
            var lineBreaks = CountLineBreaks(text);
            var lineCountChanged = item.LineBreaks != lineBreaks;
            if (lineCountChanged)
            {
                item.LineBreaks = lineBreaks;
                UpdateLineStarts(item.Index);
            }

            var document = _document;
            try
            {
                await document.ReplaceChunkAsync(item.Index, text);
                if (!ReferenceEquals(document, _document)) return;
                UpdateSelection(editor, item);
                if (lineCountChanged)
                {
                    foreach (var box in _realizedEditors.Values) UpdateLineNumbers(box);
                }
                else if (editor.TextWrapping != TextWrapping.NoWrap)
                    UpdateLineNumbers(editor);
                TextChanging?.Invoke(this, EventArgs.Empty);
            }
            catch (ObjectDisposedException) when (!ReferenceEquals(document, _document)) { }
        }

        private void ChunkEditor_GotFocus(object sender, RoutedEventArgs args)
        {
            if (_settingEditor || !(sender is RichEditBox editor) ||
                !(editor.DataContext is ChunkItem item) || item.Text == null) return;
            UpdateSelection(editor, item);
        }

        private void ChunkEditor_SelectionChanged(object sender, RoutedEventArgs args)
        {
            if (_settingEditor || !(sender is RichEditBox editor) ||
                editor.FocusState == FocusState.Unfocused ||
                !(editor.DataContext is ChunkItem item) || item.Text == null) return;
            UpdateSelection(editor, item);
            RevealEditorSelection(editor, editor.Document.Selection.EndPosition);
        }

        private void UpdateSelection(RichEditBox editor, ChunkItem item)
        {
            var previous = _activeEditor;
            _activeEditor = editor;
            var selection = editor.Document.Selection;
            var start = Math.Min(item.DisplayText.Length, selection.StartPosition);
            var end = Math.Min(item.DisplayText.Length, selection.EndPosition);
            _selection = new TextMatch(
                new TextPosition(item.Index, GetRawOffset(item.Text, start)),
                new TextPosition(item.Index, GetRawOffset(item.Text, end)), end - start);
            _previousSearch = null;
            _revealPending = false;
            item.LastStartLine = item.LastEndLine = 0;
            if (previous != null && !ReferenceEquals(previous, editor)) UpdateCurrentLine(previous);
            UpdateCurrentLine(editor);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private async void ChunkEditor_KeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (!(sender is RichEditBox editor) || !(editor.DataContext is ChunkItem item) || item.Text == null) return;
            var window = Window.Current.CoreWindow;
            var control = window.GetKeyState(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
            var shift = window.GetKeyState(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
            if (shift) return;
            var caret = editor.Document.Selection;
            var atStart = caret.EndPosition == 0;
            var atEnd = caret.StartPosition >= item.DisplayText.Length;
            var previous = (control && args.Key == VirtualKey.PageUp) ||
                (!control && (args.Key == VirtualKey.Up || args.Key == VirtualKey.Left) && atStart);
            var next = (control && args.Key == VirtualKey.PageDown) ||
                (!control && (args.Key == VirtualKey.Down || args.Key == VirtualKey.Right) && atEnd);
            if ((control && args.Key == VirtualKey.Home) || (next && item.Index + 1 < _items.Length))
            {
                args.Handled = true;
                Navigate(new TextPosition(next ? item.Index + 1 : 0, 0), true);
            }
            else if ((control && args.Key == VirtualKey.End) || (previous && item.Index > 0))
            {
                args.Handled = true;
                var index = previous ? item.Index - 1 : _items.Length - 1;
                while (index > 0 && _items[index].IsEmpty) index--;
                if (_items[index].IsEmpty) return;
                var document = _document;
                try
                {
                    var text = await document.GetChunkAsync(index);
                    if (ReferenceEquals(document, _document)) Navigate(new TextPosition(index, text.Length), true);
                }
                catch (Exception ex)
                {
                    if (ReferenceEquals(document, _document)) LoggingService.LogError($"[{nameof(ChunkedTextEditorView)}] {ex.Message}");
                }
            }
        }

        private void Navigate(TextPosition position, bool focus)
        {
            _previousSearch = null;
            Navigate(new TextMatch(position, position), focus);
        }

        private void Navigate(TextMatch selection, bool focus)
        {
            if (_items.Length == 0) return;
            if (_items[selection.Start.Chunk].IsEmpty)
            {
                var index = selection.Start.Chunk + 1;
                while (_items[index].IsEmpty) index++;
                var next = new TextPosition(index, 0);
                selection = new TextMatch(next, next.IsAtOrBefore(selection.End) ? selection.End : next, selection.DisplayLength);
            }
            _selection = selection;
            _revealPending = true;
            _focusOnReveal = focus;
            if (!_realizedEditors.ContainsKey(selection.Start.Chunk))
                ChunkList.ScrollIntoView(_items[selection.Start.Chunk]);
            foreach (var pair in _realizedEditors) ApplySelection(pair.Value, _items[pair.Key]);
            QueueReveal();
        }

        private void SelectSearchMatch(TextMatch selection, SearchContext context, bool focus)
        {
            _previousSearch = context;
            Navigate(selection, focus);
        }

        private void ApplySelection(RichEditBox editor, ChunkItem item)
        {
            if (item.Text == null || !ReferenceEquals(item, editor.DataContext)) return;
            var inSelection = item.Index >= _selection.Start.Chunk && item.Index <= _selection.End.Chunk;
            if (!inSelection && editor.Document.Selection.StartPosition == editor.Document.Selection.EndPosition) return;
            var start = item.Index == _selection.Start.Chunk ? Math.Min(GetDisplayOffset(item.Text, _selection.Start.Offset), item.DisplayText.Length) : 0;
            var end = item.Index == _selection.End.Chunk ? Math.Min(GetDisplayOffset(item.Text, _selection.End.Offset), item.DisplayText.Length) : item.DisplayText.Length;
            _settingEditor = true;
            try { editor.Document.Selection.SetRange(start, inSelection ? end : start); }
            finally { _settingEditor = false; }
        }

        private async void QueueReveal()
        {
            if (!_revealPending || !_realizedEditors.TryGetValue(_selection.Start.Chunk, out var editor)) return;
            var document = _document;
            await Dispatcher.RunAsync(CoreDispatcherPriority.Low, () =>
            {
                if (!_revealPending || !ReferenceEquals(document, _document) ||
                    !(editor.DataContext is ChunkItem item) || item.Index != _selection.Start.Chunk || item.Text == null) return;
                _revealPending = false;
                var previous = _activeEditor;
                _activeEditor = editor;
                if (_focusOnReveal)
                {
                    _settingEditor = true;
                    try { editor.Focus(FocusState.Programmatic); }
                    finally { _settingEditor = false; }
                }
                if (previous != null && !ReferenceEquals(previous, editor)) UpdateCurrentLine(previous);
                UpdateCurrentLine(editor);
                RevealEditorSelection(editor, editor.Document.Selection.StartPosition);
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        private void RevealEditorSelection(RichEditBox editor, int caret)
        {
            var viewport = _viewport;
            if (viewport == null || viewport.ViewportHeight <= 0 || editor.ActualHeight <= 0 || editor.Parent == null) return;
            editor.Document.GetRange(caret, caret).GetRect(PointOptions.ClientCoordinates, out var bounds, out _);
            var point = editor.TransformToVisual(viewport).TransformPoint(new Point(bounds.X + editor.Padding.Left, bounds.Y));
            var x = Math.Min(0, point.X - 6) + Math.Max(0, point.X - viewport.ViewportWidth + 20);
            var y = Math.Min(0, point.Y - 4) + Math.Max(0, point.Y + bounds.Height - viewport.ViewportHeight + 4);
            if (x != 0 || y != 0)
                viewport.ChangeView(x == 0 ? (double?)null : Math.Max(0, viewport.HorizontalOffset + x),
                    y == 0 ? (double?)null : Math.Max(0, viewport.VerticalOffset + y), null, true);
        }

        private void ApplyAppearance(RichEditBox editor)
        {
            editor.FontFamily = _appearance.FontFamily;
            editor.FontSize = _appearance.FontSize;
            editor.FontWeight = _appearance.FontWeight;
            editor.FontStyle = _appearance.FontStyle;
            editor.TextWrapping = _appearance.TextWrapping;
            editor.SelectionHighlightColor = _appearance.SelectionHighlightColor;
            editor.SelectionHighlightColorWhenNotFocused = _appearance.SelectionHighlightColorWhenNotFocused;
            editor.SelectionFlyout = null;
            var format = editor.Document.GetDefaultParagraphFormat();
            format.SetLineSpacing(LineSpacingRule.Exactly, (float)editor.FontSize);
            editor.Document.SetDefaultParagraphFormat(format);
        }

        private void ChunkEditor_SizeChanged(object sender, SizeChangedEventArgs args)
        {
            if (!(sender is RichEditBox editor)) return;
            if (editor.DataContext is ChunkItem item && item.Text != null) item.MeasuredHeight = args.NewSize.Height;
            UpdateLineNumbers(editor);
            UpdateCurrentLine(editor);
        }

        private void UpdateLineNumbers(RichEditBox editor)
        {
            if (!(editor.DataContext is ChunkItem item) || item.DisplayText == null ||
                !((editor.Parent as Grid)?.FindName("LineNumbers") is Canvas canvas)) return;
            canvas.Children.Clear();
            canvas.Width = _displayLineNumbers && editor.Visibility == Visibility.Visible
                ? (_lineStarts[_items.Length] + 1).ToString().Length * editor.FontSize * 0.67 + 10 : 0;
            if (canvas.Width == 0 || editor.ActualHeight == 0) return;
            var offset = 0;
            var line = _lineStarts[item.Index] + 1;
            do
            {
                editor.Document.GetRange(offset, offset).GetRect(PointOptions.ClientCoordinates, out var bounds, out _);
                var number = new TextBlock
                {
                    Text = (line++).ToString(),
                    FontSize = Math.Max(8, editor.FontSize * 0.85),
                    Width = canvas.Width - 5,
                    TextAlignment = TextAlignment.Right,
                    Opacity = 0.65
                };
                Canvas.SetTop(number, bounds.Y + Math.Max(0, (bounds.Height - number.FontSize * 1.2) / 2));
                canvas.Children.Add(number);
                offset = item.DisplayText.IndexOf('\n', offset) + 1;
            } while (offset > 0);
        }

        private void UpdateCurrentLine(RichEditBox editor)
        {
            if (!(editor.Parent is Grid grid) || !(grid.FindName("CurrentLine") is Border highlight)) return;
            if (!_displayLineHighlighter || !ReferenceEquals(_activeEditor, editor) || !_selection.IsEmpty || editor.ActualHeight == 0)
            {
                highlight.Visibility = Visibility.Collapsed;
                return;
            }
            editor.Document.Selection.GetRect(PointOptions.ClientCoordinates, out var bounds, out _);
            Canvas.SetTop(highlight, bounds.Y);
            highlight.Width = Math.Max(ActualWidth, grid.ActualWidth);
            highlight.Height = bounds.Height;
            highlight.Visibility = Visibility.Visible;
        }

        private void UpdateLineStarts(int firstChanged)
        {
            for (var index = firstChanged; index < _items.Length; index++)
                _lineStarts[index + 1] = _lineStarts[index] + _items[index].LineBreaks;
        }

        private void GetLineAndColumn(TextPosition position, out int line, out int column)
        {
            line = 1;
            column = 1;
            if (position.Chunk >= _items.Length) return;
            var item = _items[position.Chunk];
            line += _lineStarts[item.Index];
            if (item.Text == null)
            {
                if (item.LastStartLine > 0)
                {
                    var isStart = position.IsAtOrBefore(_selection.Start);
                    line = isStart ? item.LastStartLine : item.LastEndLine;
                    column = isStart ? item.LastStartColumn : item.LastEndColumn;
                }
                return;
            }
            var end = Math.Min(item.Text.Length, position.Offset);
            for (var offset = 0; offset < end; offset++)
            {
                var character = item.Text[offset];
                if (character == '\n' || character == '\r')
                {
                    line++;
                    column = 1;
                    if (character == '\r' && offset + 1 < end && item.Text[offset + 1] == '\n') offset++;
                }
                else column++;
            }
        }

        private void SetPlaceholder(ChunkItem item)
        {
            if (_appearance == null) return;
            var rows = item.LineBreaks + (item.Index == _items.Length - 1 ? 1 : 0);
            item.PlaceholderHeight = item.MeasuredHeight > 0 ? item.MeasuredHeight : Math.Max(1, rows) * _estimatedLineHeight;
        }

        private static int CountLineBreaks(string text)
        {
            var count = 0;
            for (var index = 0; index < text.Length; index++)
            {
                if (text[index] == '\n' || (text[index] == '\r' && (index + 1 == text.Length || text[index + 1] != '\n')))
                    count++;
            }
            return count;
        }

        private static T FindChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is T found) return found;
                var descendant = FindChild<T>(child);
                if (descendant != null) return descendant;
            }
            return null;
        }

        public sealed class ChunkItem : INotifyPropertyChanged
        {
            private double _placeholderHeight;

            internal ChunkItem(int index, int lineBreaks)
            {
                Index = index;
                LineBreaks = lineBreaks;
            }

            public int Index { get; }
            internal int LineBreaks { get; set; }
            internal bool IsEmpty { get; set; }
            internal string Text { get; set; }
            internal string DisplayText { get; set; }
            internal CancellationTokenSource LoadCancellation { get; set; }
            internal double MeasuredHeight { get; set; }
            internal int LastStartLine;
            internal int LastEndLine;
            internal int LastStartColumn;
            internal int LastEndColumn;

            public double PlaceholderHeight
            {
                get => _placeholderHeight;
                internal set
                {
                    if (_placeholderHeight == value) return;
                    _placeholderHeight = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlaceholderHeight)));
                }
            }

            public event PropertyChangedEventHandler PropertyChanged;
        }
    }
}
