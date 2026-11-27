namespace Notepads.Controls.TextEditor
{
    using System;
    using System.Collections.ObjectModel;
    using System.ComponentModel;
    using System.Threading.Tasks;
    using Windows.System;
    using Windows.UI.Xaml;
    using Windows.UI.Xaml.Controls;
    using Windows.UI.Xaml.Input;
    using Windows.UI.Xaml.Media;
    using Notepads.Services;
    using Notepads.Utilities;

    public sealed partial class ChunkedTextEditorView : UserControl, IDisposable
    {
        private ChunkedTextDocument _document;
        private TextBox _activeTextBox;
        private int _generation;
        private int _requestedFocusIndex = -1;

        public event EventHandler TextChanging;
        public event EventHandler SelectionChanged;

        public ObservableCollection<ChunkItem> Items { get; } = new ObservableCollection<ChunkItem>();

        public ChunkedTextEditorView()
        {
            InitializeComponent();
            ChunkList.ItemsSource = Items;
        }

        public async Task InitializeAsync(ChunkedTextDocument document)
        {
            _document = document ?? throw new ArgumentNullException(nameof(document));
            _generation++;
            _activeTextBox = null;
            _requestedFocusIndex = -1;
            ChunkList.ItemsSource = null;
            Items.Clear();
            for (var index = 0; index < document.ChunkCount; index++)
            {
                Items.Add(new ChunkItem(index));
            }

            if (Items.Count > 0)
            {
                Items[0].IsRealized = true;
                await EnsureChunkLoadedAsync(0);
            }
            ChunkList.ItemsSource = Items;
        }

        public async Task MoveToChunkAsync(int index)
        {
            if (index < 0 || index >= Items.Count) return;
            var item = Items[index];
            _requestedFocusIndex = index;
            item.IsRealized = true;
            try { await EnsureChunkLoadedAsync(index); }
            catch (Exception) { return; } // The load error is displayed on the item.
            if (index >= Items.Count || !ReferenceEquals(Items[index], item)) return;
            ChunkList.ScrollIntoView(item);
            TryFocusChunk(item);
        }

        public void TypeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (_activeTextBox != null)
            {
                var start = _activeTextBox.SelectionStart;
                _activeTextBox.SelectedText = text;
                _activeTextBox.SelectionStart = start + text.Length;
            }
        }

        public void FocusEditor()
        {
            if (_activeTextBox != null) _activeTextBox.Focus(FocusState.Programmatic);
            else _ = MoveToChunkAsync(0);
        }

        public void Dispose()
        {
            _generation++;
            _document = null;
            _activeTextBox = null;
            _requestedFocusIndex = -1;
            Items.Clear();
        }

        private async void ChunkList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (!(args.Item is ChunkItem item)) return;
            if (args.InRecycleQueue)
            {
                if (FindTextBox(args.ItemContainer) is TextBox textBox)
                {
                    item.EstimatedHeight = Math.Max(256, textBox.ActualHeight);
                    if (ReferenceEquals(_activeTextBox, textBox)) _activeTextBox = null;
                }
                item.IsRealized = false;
                item.LoadVersion++;
                item.IsLoaded = false;
                item.Text = string.Empty;
                return;
            }

            item.IsRealized = true;
            if (item.IsLoaded) return;
            // Wait until the container has its new data context before supplying text.
            if (args.Phase == 0)
            {
                args.RegisterUpdateCallback(ChunkList_ContainerContentChanging);
                return;
            }
            try { await EnsureChunkLoadedAsync(item.Index); }
            catch (Exception) { } // async event handlers must not terminate the app on IO errors.
        }

        private async Task EnsureChunkLoadedAsync(int index)
        {
            if (index < 0 || index >= Items.Count) return;
            var item = Items[index];
            if (item.IsLoaded || _document == null) return;
            var generation = _generation;
            while (!item.IsLoaded && item.IsRealized && generation == _generation)
            {
                var task = item.LoadTask ?? (item.LoadTask = LoadChunkAsync(_document, item, generation, item.LoadVersion));
                try
                {
                    await task;
                }
                finally
                {
                    if (ReferenceEquals(item.LoadTask, task)) item.LoadTask = null;
                }
            }
        }

        private async Task LoadChunkAsync(ChunkedTextDocument document, ChunkItem item, int generation, int loadVersion)
        {
            try
            {
                var text = await document.GetChunkAsync(item.Index);
                if (generation != _generation || !item.IsRealized || loadVersion != item.LoadVersion) return;
                item.LoadError = null;
                item.Text = text;
                item.IsLoaded = true;
                TryFocusChunk(item);
            }
            catch (Exception ex)
            {
                if (generation != _generation) return;
                item.LoadError = ex.Message;
                LoggingService.LogError($"[{nameof(ChunkedTextEditorView)}] Failed to load chunk {item.Index}: {ex.Message}");
                throw;
            }
        }

        private async void ChunkTextBox_TextChanging(TextBox textBox, TextBoxTextChangingEventArgs args)
        {
            // TextChanging runs synchronously, before a fast scroll can recycle this
            // control and replace its data context.
            if (!ReferenceEquals(_activeTextBox, textBox) ||
                !(textBox.DataContext is ChunkItem item) || !item.IsLoaded || _document == null) return;
            if (item.Text == textBox.Text) return;
            item.Text = textBox.Text;
            var document = _document;
            var generation = _generation;
            try
            {
                await document.ReplaceChunkAsync(item.Index, item.Text);
            }
            catch (ObjectDisposedException) when (generation != _generation)
            {
                return;
            }
            if (generation != _generation) return;
            TextChanging?.Invoke(this, EventArgs.Empty);
        }

        private void ChunkTextBox_KeyDown(object sender, KeyRoutedEventArgs args)
        {
            if (!(sender is TextBox textBox) || !(textBox.DataContext is ChunkItem item)) return;
            if (args.Key == VirtualKey.PageDown &&
                Window.Current.CoreWindow.GetKeyState(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                args.Handled = true;
                _ = MoveToChunkAsync(item.Index + 1);
            }
            else if (args.Key == VirtualKey.PageUp &&
                     Window.Current.CoreWindow.GetKeyState(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                args.Handled = true;
                _ = MoveToChunkAsync(item.Index - 1);
            }

            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ChunkTextBox_GotFocus(object sender, RoutedEventArgs args)
        {
            _activeTextBox = sender as TextBox;
            _requestedFocusIndex = -1;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private void ChunkTextBox_Loaded(object sender, RoutedEventArgs args)
        {
            if (sender is TextBox textBox && textBox.DataContext is ChunkItem item) TryFocusChunk(item);
        }

        private void TryFocusChunk(ChunkItem item)
        {
            if (item.Index != _requestedFocusIndex || !item.IsLoaded) return;
            if (ChunkList.ContainerFromItem(item) is ListViewItem container)
            {
                FindTextBox(container)?.Focus(FocusState.Programmatic);
            }
        }

        private static TextBox FindTextBox(DependencyObject parent)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is TextBox textBox) return textBox;
                if (FindTextBox(child) is TextBox nested) return nested;
            }
            return null;
        }

        public sealed class ChunkItem : INotifyPropertyChanged
        {
            private string _text = string.Empty;
            private bool _isLoaded;
            private double _estimatedHeight = 256;
            private string _loadError;

            public ChunkItem(int index) { Index = index; }

            public int Index { get; }

            public bool IsRealized { get; set; }

            internal Task LoadTask { get; set; }

            internal int LoadVersion { get; set; }

            public string LoadError
            {
                get => _loadError;
                set
                {
                    if (_loadError == value) return;
                    _loadError = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LoadError)));
                }
            }

            public bool IsLoaded
            {
                get => _isLoaded;
                set
                {
                    if (_isLoaded == value) return;
                    _isLoaded = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLoaded)));
                }
            }

            public double EstimatedHeight
            {
                get => _estimatedHeight;
                set
                {
                    if (_estimatedHeight == value) return;
                    _estimatedHeight = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EstimatedHeight)));
                }
            }

            public string Text
            {
                get => _text;
                set
                {
                    if (_text == value) return;
                    _text = value ?? string.Empty;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
                }
            }

            public event PropertyChangedEventHandler PropertyChanged;
        }
    }
}
