// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2024, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE file in the project root for license information.
// ---------------------------------------------------------------------------------------------

namespace Notepads.Controls.TextEditor
{
    using System;
    using Windows.UI;
    using Windows.UI.Text;
    using Windows.UI.Xaml;
    using Windows.UI.Xaml.Media;
    using Notepads.Extensions;
    using Notepads.Services;

    public partial class TextEditorCore
    {
        internal event EventHandler RenderingSettingsChanged;

        internal void HookExternalEvents()
        {
            AppSettingsService.OnFontFamilyChanged += EditorSettingsService_OnFontFamilyChanged;
            AppSettingsService.OnFontSizeChanged += EditorSettingsService_OnFontSizeChanged;
            AppSettingsService.OnFontStyleChanged += EditorSettingsService_OnFontStyleChanged;
            AppSettingsService.OnFontWeightChanged += EditorSettingsService_OnFontWeightChanged;
            AppSettingsService.OnDefaultTextWrappingChanged += EditorSettingsService_OnDefaultTextWrappingChanged;
            AppSettingsService.OnHighlightMisspelledWordsChanged += EditorSettingsService_OnHighlightMisspelledWordsChanged;
            AppSettingsService.OnDefaultDisplayLineNumbersViewStateChanged += EditorSettingsService_OnDefaultDisplayLineNumbersViewStateChanged;
            AppSettingsService.OnDefaultLineHighlighterViewStateChanged += EditorSettingsService_OnDefaultLineHighlighterViewStateChanged;

            ThemeSettingsService.OnAccentColorChanged += ThemeSettingsService_OnAccentColorChanged;
        }

        internal void UnhookExternalEvents()
        {
            AppSettingsService.OnFontFamilyChanged -= EditorSettingsService_OnFontFamilyChanged;
            AppSettingsService.OnFontSizeChanged -= EditorSettingsService_OnFontSizeChanged;
            AppSettingsService.OnFontStyleChanged -= EditorSettingsService_OnFontStyleChanged;
            AppSettingsService.OnFontWeightChanged -= EditorSettingsService_OnFontWeightChanged;
            AppSettingsService.OnDefaultTextWrappingChanged -= EditorSettingsService_OnDefaultTextWrappingChanged;
            AppSettingsService.OnHighlightMisspelledWordsChanged -= EditorSettingsService_OnHighlightMisspelledWordsChanged;
            AppSettingsService.OnDefaultDisplayLineNumbersViewStateChanged -= EditorSettingsService_OnDefaultDisplayLineNumbersViewStateChanged;
            AppSettingsService.OnDefaultLineHighlighterViewStateChanged -= EditorSettingsService_OnDefaultLineHighlighterViewStateChanged;

            ThemeSettingsService.OnAccentColorChanged -= ThemeSettingsService_OnAccentColorChanged;
        }

        private async void EditorSettingsService_OnFontFamilyChanged(object sender, string fontFamily)
        {
            await Dispatcher.CallOnUIThreadAsync(() =>
            {
                FontFamily = new FontFamily(fontFamily);
                SetDefaultTabStopAndLineSpacing(FontFamily, FontSize);
                RenderingSettingsChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        private async void EditorSettingsService_OnFontSizeChanged(object sender, int fontSize)
        {
            await Dispatcher.CallOnUIThreadAsync(() =>
            {
                FontSize = fontSize;
            });
        }

        private async void EditorSettingsService_OnFontStyleChanged(object sender, FontStyle fontStyle)
        {
            await Dispatcher.CallOnUIThreadAsync(() =>
            {
                FontStyle = fontStyle;
                RenderingSettingsChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        private async void EditorSettingsService_OnFontWeightChanged(object sender, FontWeight fontWeight)
        {
            await Dispatcher.CallOnUIThreadAsync(() =>
            {
                FontWeight = fontWeight;
                RenderingSettingsChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        private async void EditorSettingsService_OnDefaultTextWrappingChanged(object sender, TextWrapping textWrapping)
        {
            await Dispatcher.CallOnUIThreadAsync(() =>
            {
                TextWrapping = textWrapping;
            });
        }

        private async void EditorSettingsService_OnHighlightMisspelledWordsChanged(object sender, bool isSpellCheckEnabled)
        {
            await Dispatcher.CallOnUIThreadAsync(() =>
            {
                IsSpellCheckEnabled = isSpellCheckEnabled;
            });
        }

        private async void EditorSettingsService_OnDefaultDisplayLineNumbersViewStateChanged(object sender, bool displayLineNumbers)
        {
            await Dispatcher.CallOnUIThreadAsync(() =>
            {
                DisplayLineNumbers = displayLineNumbers;
                RenderingSettingsChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        private async void EditorSettingsService_OnDefaultLineHighlighterViewStateChanged(object sender, bool displayLineHighlighter)
        {
            await Dispatcher.CallOnUIThreadAsync(() =>
            {
                DisplayLineHighlighter = displayLineHighlighter;
                RenderingSettingsChanged?.Invoke(this, EventArgs.Empty);
            });
        }

        private async void ThemeSettingsService_OnAccentColorChanged(object sender, Color color)
        {
            await Dispatcher.CallOnUIThreadAsync(() =>
            {
                SelectionHighlightColor = new SolidColorBrush(color);
                SelectionHighlightColorWhenNotFocused = new SolidColorBrush(color);
                RenderingSettingsChanged?.Invoke(this, EventArgs.Empty);
            });
        }
    }
}
