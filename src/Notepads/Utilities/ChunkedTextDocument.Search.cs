namespace Notepads.Utilities
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text;
    using System.Text.RegularExpressions;
    using System.Threading;
    using System.Threading.Tasks;
    using Notepads.Controls.FindAndReplace;

    public sealed partial class ChunkedTextDocument
    {
        internal Task<SearchResult> SearchAsync(
            FindAndReplaceEventArgs request, TextMatch selection, LineEnding lineEnding,
            bool wrap, bool skipEmptyMatch, CancellationToken cancellationToken)
        {
            return Task.Run(async () =>
            {
                Dictionary<int, string> modified;
                long version;
                await _cacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    ThrowIfDisposed();
                    modified = new Dictionary<int, string>(_modifiedChunks);
                    version = _editVersion;
                }
                finally
                {
                    _cacheLock.Release();
                }

                var result = new SearchResult();
                var forward = request.SearchDirection == SearchDirection.Next;
                var replaceAll = request.FindAndReplaceMode == FindAndReplaceMode.ReplaceAll;
                var findOnly = request.FindAndReplaceMode == FindAndReplaceMode.FindOnly;
                var cursor = forward == findOnly ? selection.End : selection.Start;
                var replacement = request.ReplaceText ?? string.Empty;

                using (var stream = await _sourceFile.OpenStreamForReadAsync().ConfigureAwait(false))
                {
                    var reader = new SearchReader(this, stream, modified, cancellationToken);
                    if (request.SearchContext.UseRegex)
                    {
                        var options = RegexOptions.Multiline;
                        if (!request.SearchContext.MatchCase) options |= RegexOptions.IgnoreCase;
                        if (!forward && !replaceAll) options |= RegexOptions.RightToLeft;
                        try
                        {
                            var regex = new Regex(request.SearchContext.SearchText, options, TimeSpan.FromSeconds(2));
                            replacement = replacement.Replace("\\r", "\r").Replace("\\n", "\n").Replace("\\t", "\t");
                            await SearchRegexAsync(reader, result, regex, replacement, cursor, forward,
                                findOnly, replaceAll, wrap, skipEmptyMatch, lineEnding).ConfigureAwait(false);
                        }
                        catch (ArgumentException)
                        {
                            result.RegexError = true;
                        }
                        catch (RegexMatchTimeoutException)
                        {
                            result.RegexError = true;
                        }
                    }
                    else
                    {
                        await SearchLiteralAsync(reader, request.SearchContext, result, cursor, forward,
                            findOnly, replaceAll, wrap, LineEndingUtility.ApplyLineEnding(replacement, lineEnding))
                            .ConfigureAwait(false);
                    }

                    if (!result.RegexError && !findOnly)
                    {
                        foreach (var pair in result.Edits)
                        {
                            var original = await reader.GetTextAsync(pair.Key).ConfigureAwait(false);
                            var edit = pair.Value;
                            edit.Text.Append(original, edit.End, original.Length - edit.End);
                            var updated = edit.Text.ToString();
                            if (updated != original) result.Changes[pair.Key] = updated;
                        }
                    }
                    result.Edits.Clear();
                }

                await _cacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    ThrowIfDisposed();
                    cancellationToken.ThrowIfCancellationRequested();
                    if (version != _editVersion) return new SearchResult { Superseded = true };
                    if (result.Changes.Count > 0)
                    {
                        foreach (var pair in result.Changes) _modifiedChunks[pair.Key] = pair.Value;
                        _editVersion++;
                    }
                    return result;
                }
                finally
                {
                    _cacheLock.Release();
                }
            }, cancellationToken);
        }

        private static async Task SearchLiteralAsync(SearchReader reader, SearchContext context, SearchResult result,
            TextPosition cursor, bool forward, bool findOnly, bool replaceAll, bool wrap, string replacement)
        {
            var query = context.SearchText;
            if (string.IsNullOrEmpty(query)) return;
            var comparison = context.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var displayLength = NormalizeLineEndings(query).Length;
            var direction = forward ? 1 : -1;
            var start = replaceAll ? 0 : cursor.Chunk;
            var nextPosition = replaceAll ? new TextPosition(0, 0) : cursor;
            var count = reader.Count;

            var firstPassCount = forward ? count - start : start + 1;
            var iterations = wrap ? count + (forward ? 1L : 0L) : firstPassCount;
            TextMatch? wrappedMatch = null;
            for (var visited = 0L; visited < iterations; visited++)
            {
                var index = (int)((start + direction * visited + count) % count);
                if (replaceAll && index < nextPosition.Chunk) continue;

                var chunk = await reader.GetTextAsync(index).ConfigureAwait(false);
                if (chunk.Length == 0) continue;
                var prefix = context.MatchWholeWord ? await reader.GetPreviousCharacterAsync(index).ConfigureAwait(false) : string.Empty;
                var suffix = await reader.GetFollowingTextAsync(index, query.Length - (context.MatchWholeWord ? 0 : 1))
                    .ConfigureAwait(false);
                var window = prefix + chunk + suffix;
                var offset = prefix.Length;
                if (forward && (visited == 0 || replaceAll) && index == nextPosition.Chunk)
                    offset += Math.Min(nextPosition.Offset, chunk.Length);

                TextMatch? previous = null;
                while (offset < prefix.Length + chunk.Length)
                {
                    var hit = window.IndexOf(query, offset, comparison);
                    if (hit < 0 || hit >= prefix.Length + chunk.Length) break;
                    var end = hit + query.Length;
                    offset = hit + 1;
                    if (context.MatchWholeWord &&
                        ((hit > 0 && char.IsLetterOrDigit(window[hit - 1])) ||
                         (end < window.Length && char.IsLetterOrDigit(window[end])))) continue;

                    var endPosition = await reader.GetEndPositionAsync(index, end - prefix.Length).ConfigureAwait(false);
                    var match = new TextMatch(new TextPosition(index, hit - prefix.Length), endPosition, displayLength);
                    if (!forward)
                    {
                        if (visited >= firstPassCount || endPosition.IsAtOrBefore(cursor))
                            previous = match;
                        else if (wrap && (!wrappedMatch.HasValue || wrappedMatch.Value.Start.Chunk == index))
                            wrappedMatch = match;
                        else
                            break;
                        continue;
                    }

                    result.Match = match;
                    if (findOnly) return;
                    await AddReplacementAsync(reader, result, match, replacement).ConfigureAwait(false);
                    if (!replaceAll) return;
                    nextPosition = match.End;
                    offset = end;
                }
                if (previous.HasValue)
                {
                    result.Match = previous;
                    if (!findOnly)
                        await AddReplacementAsync(reader, result, previous.Value, replacement).ConfigureAwait(false);
                    return;
                }
            }
            if (wrappedMatch.HasValue) result.Match = wrappedMatch;
        }

        private static async Task SearchRegexAsync(SearchReader reader, SearchResult result, Regex regex, string replacement,
            TextPosition cursor, bool forward, bool findOnly, bool replaceAll, bool wrap, bool skipEmptyMatch, LineEnding lineEnding)
        {
            // The .NET regex engine needs the complete input for anchors, lookarounds and backreferences.
            var starts = new int[reader.Count + 1];
            var builder = new StringBuilder();
            var cursorOffset = 0;
            for (var index = 0; index < reader.Count; index++)
            {
                var raw = await reader.GetTextAsync(index).ConfigureAwait(false);
                if (index == cursor.Chunk) cursorOffset = builder.Length + GetDisplayOffset(raw, cursor.Offset);
                builder.Append(NormalizeLineEndings(raw));
                starts[index + 1] = builder.Length;
            }
            var text = builder.ToString();
            builder = null;
            if (replaceAll) cursorOffset = 0;
            if (skipEmptyMatch && findOnly) cursorOffset += forward ? 1 : -1;
            Match match = null;
            if (cursorOffset >= 0 && cursorOffset <= text.Length) match = regex.Match(text, cursorOffset);
            if ((match == null || !match.Success) && wrap) match = regex.Match(text, forward ? 0 : text.Length);
            while (match != null && match.Success)
            {
                var start = await RegexPositionAsync(reader, starts, match.Index).ConfigureAwait(false);
                var end = match.Length == 0 ? start : await RegexPositionAsync(reader, starts, match.Index + match.Length).ConfigureAwait(false);
                result.Match = new TextMatch(start, end, match.Length);
                if (findOnly) return;
                var value = replaceAll ? match.Result(replacement) : replacement;
                await AddReplacementAsync(reader, result, result.Match.Value, LineEndingUtility.ApplyLineEnding(value, lineEnding))
                    .ConfigureAwait(false);
                if (!replaceAll) return;
                match = match.NextMatch();
            }
        }

        private static async Task<TextPosition> RegexPositionAsync(SearchReader reader, int[] starts, int offset)
        {
            var index = Array.BinarySearch(starts, offset);
            if (index < 0) index = ~index - 1;
            else while (index + 1 < starts.Length && starts[index + 1] == offset) index++;
            index = Math.Min(index, reader.Count - 1);
            var text = await reader.GetTextAsync(index).ConfigureAwait(false);
            return new TextPosition(index, GetRawOffset(text, offset - starts[index]));
        }

        private static async Task AddReplacementAsync(SearchReader reader, SearchResult result, TextMatch match, string replacement)
        {
            result.CaretAfterReplace = match.Start;
            for (var index = match.Start.Chunk; index <= match.End.Chunk; index++)
            {
                var original = await reader.GetTextAsync(index).ConfigureAwait(false);
                var start = index == match.Start.Chunk ? match.Start.Offset : 0;
                var end = index == match.End.Chunk ? match.End.Offset : original.Length;
                var insert = index == match.Start.Chunk ? replacement : string.Empty;
                if (start == end && insert.Length == 0) continue;
                if (!result.Edits.TryGetValue(index, out var edit))
                    result.Edits[index] = edit = new ChunkEdit();
                if (index == match.Start.Chunk)
                    result.CaretAfterReplace = new TextPosition(index, edit.Text.Length + start - edit.End + insert.Length);
                edit.Text.Append(original, edit.End, start - edit.End);
                edit.Text.Append(insert);
                edit.End = end;
            }
        }

        internal static string NormalizeLineEndings(string value) => value.Replace("\r\n", "\n").Replace('\r', '\n');

        internal static int GetDisplayOffset(string text, int rawOffset)
        {
            rawOffset = Math.Min(rawOffset, text.Length);
            var offset = rawOffset;
            for (var index = text.IndexOf('\r'); index >= 0 && index + 1 < rawOffset; index = text.IndexOf('\r', index + 1))
            {
                if (text[index + 1] == '\n') offset--;
            }
            return offset;
        }

        internal static int GetRawOffset(string text, int displayOffset)
        {
            var offset = displayOffset;
            for (var index = text.IndexOf('\r'); index >= 0 && index < offset && index + 1 < text.Length; index = text.IndexOf('\r', index + 1))
            {
                if (text[index + 1] == '\n') offset++;
            }
            return Math.Min(offset, text.Length);
        }

        internal readonly struct TextPosition
        {
            public TextPosition(int chunk, int offset) { Chunk = chunk; Offset = offset; }
            public int Chunk { get; }
            public int Offset { get; }
            public bool IsAtOrBefore(TextPosition other) =>
                Chunk < other.Chunk || (Chunk == other.Chunk && Offset <= other.Offset);
        }

        internal readonly struct TextMatch
        {
            public TextMatch(TextPosition start, TextPosition end, int displayLength = 0)
            {
                Start = start;
                End = end;
                DisplayLength = displayLength;
            }
            public TextPosition Start { get; }
            public TextPosition End { get; }
            public int DisplayLength { get; }
            public bool IsEmpty => Start.Chunk == End.Chunk && Start.Offset == End.Offset;
        }

        internal sealed class SearchResult
        {
            public TextMatch? Match { get; set; }
            public bool RegexError { get; set; }
            public bool Superseded { get; set; }
            public TextPosition CaretAfterReplace { get; set; }
            public Dictionary<int, string> Changes { get; } = new Dictionary<int, string>();
            internal Dictionary<int, ChunkEdit> Edits { get; } = new Dictionary<int, ChunkEdit>();
        }

        internal sealed class ChunkEdit
        {
            public StringBuilder Text { get; } = new StringBuilder();
            public int End { get; set; }
        }

        private sealed class SearchReader
        {
            private readonly ChunkedTextDocument _document;
            private readonly Stream _stream;
            private readonly Dictionary<int, string> _modified;
            private readonly CancellationToken _cancellationToken;
            private readonly byte[] _buffer = new byte[DefaultChunkSize + 8];
            private readonly string[] _recentText = new string[4];
            private readonly int[] _recentIndex = { -1, -1, -1, -1 };

            public SearchReader(ChunkedTextDocument document, Stream stream, Dictionary<int, string> modified, CancellationToken cancellationToken)
            {
                _document = document;
                _stream = stream;
                _modified = modified;
                _cancellationToken = cancellationToken;
            }

            public int Count => _document.ChunkCount;

            public async Task<string> GetTextAsync(int index)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (_modified.TryGetValue(index, out var text)) return text;
                var slot = index % _recentText.Length;
                if (_recentIndex[slot] == index) return _recentText[slot];
                text = await _document.ReadChunkAsync(_stream, index, _buffer, _cancellationToken).ConfigureAwait(false);
                _recentIndex[slot] = index;
                return _recentText[slot] = text;
            }

            public async Task<string> GetPreviousCharacterAsync(int index)
            {
                for (var previous = index - 1; previous >= 0; previous--)
                {
                    var text = await GetTextAsync(previous).ConfigureAwait(false);
                    if (text.Length > 0) return text.Substring(text.Length - 1);
                }
                return string.Empty;
            }

            public async Task<string> GetFollowingTextAsync(int index, int length)
            {
                if (length <= 0 || index + 1 >= Count) return string.Empty;
                var text = await GetTextAsync(index + 1).ConfigureAwait(false);
                if (length <= text.Length) return text.Substring(0, length);
                var builder = new StringBuilder(text);
                for (var next = index + 2; next < Count && builder.Length < length; next++)
                {
                    text = await GetTextAsync(next).ConfigureAwait(false);
                    builder.Append(text, 0, Math.Min(text.Length, length - builder.Length));
                }
                return builder.ToString();
            }

            public async Task<TextPosition> GetEndPositionAsync(int index, int offset)
            {
                while (true)
                {
                    var text = await GetTextAsync(index).ConfigureAwait(false);
                    if (offset <= text.Length) return new TextPosition(index, offset);
                    offset -= text.Length;
                    index++;
                }
            }
        }
    }
}
