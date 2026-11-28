// ---------------------------------------------------------------------------------------------
//  Copyright (c) 2019-2024, Jiaqi (0x7c13) Liu. All rights reserved.
//  See LICENSE file in the project root for license information.
// ---------------------------------------------------------------------------------------------

namespace Notepads.Utilities
{
    using System;
    using System.Collections.Generic;
    using System.IO;
    using System.Text;
    using System.Threading;
    using System.Threading.Tasks;
    using Windows.Storage;

    /// <summary>
    /// Provides bounded-memory access to a text file split at encoding-safe byte offsets.
    /// It is intended to back a virtualized editor viewport; only requested chunks are decoded.
    /// </summary>
    public sealed partial class ChunkedTextDocument : IDisposable
    {
        // Native text controls lay out the entire string, even in a virtualized list.
        // Bound both bytes and lines so a single item cannot stall the UI thread.
        public const int DefaultChunkSize = 16 * 1024;
        private const int MaximumLinesPerChunk = 64;
        private const int DefaultCacheCapacity = 8;
        private const int ReadBufferSize = 128 * 1024;

        private readonly StorageFile _sourceFile;
        private readonly Encoding _encoding;
        private readonly IReadOnlyList<Chunk> _chunks;
        private readonly int _cacheCapacity;
        private readonly bool _hasByteOrderMark;
        private readonly Dictionary<int, LinkedListNode<CachedChunk>> _cache = new Dictionary<int, LinkedListNode<CachedChunk>>();
        private readonly LinkedList<CachedChunk> _leastRecentlyUsed = new LinkedList<CachedChunk>();
        private readonly Dictionary<int, string> _modifiedChunks = new Dictionary<int, string>();
        private readonly SemaphoreSlim _cacheLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _readLock = new SemaphoreSlim(1, 1);
        private long _editVersion;

        private volatile bool _disposed;

        private ChunkedTextDocument(
            StorageFile sourceFile,
            Encoding encoding,
            IReadOnlyList<Chunk> chunks,
            int cacheCapacity,
            bool hasByteOrderMark)
        {
            _sourceFile = sourceFile;
            _encoding = encoding;
            _chunks = chunks;
            _cacheCapacity = cacheCapacity;
            _hasByteOrderMark = hasByteOrderMark;
        }

        public StorageFile SourceFile => _sourceFile;

        public Encoding Encoding => _encoding;

        public int ChunkCount => _chunks.Count;

        public ulong FileSize
        {
            get
            {
                var last = _chunks[_chunks.Count - 1];
                return (ulong)(last.Offset + last.Length);
            }
        }

        public bool HasUnsavedChanges => _modifiedChunks.Count != 0;

        public ChunkInfo GetChunkInfo(int index)
        {
            ThrowIfDisposed();
            ValidateChunkIndex(index);
            var chunk = _chunks[index];
            return new ChunkInfo(index, chunk.Offset, chunk.Length, chunk.LineBreaks);
        }

        public static bool CanVirtualize(Encoding encoding)
        {
            if (encoding == null) return false;

            return encoding.IsSingleByte || encoding is UTF8Encoding ||
                   encoding.CodePage == Encoding.Unicode.CodePage ||
                   encoding.CodePage == Encoding.BigEndianUnicode.CodePage ||
                   encoding.CodePage == Encoding.UTF32.CodePage ||
                   encoding.CodePage == 12001;
        }

        public static async Task<ChunkedTextDocument> CreateAsync(
            StorageFile sourceFile,
            Encoding encoding,
            int chunkSize = DefaultChunkSize,
            int cacheCapacity = DefaultCacheCapacity)
        {
            if (sourceFile == null) throw new ArgumentNullException(nameof(sourceFile));
            if (!CanVirtualize(encoding))
            {
                throw new NotSupportedException("Chunked text documents require a single-byte, UTF-8, UTF-16, or UTF-32 encoding.");
            }
            if (chunkSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkSize));
            if (cacheCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(cacheCapacity));

            var (chunks, hasByteOrderMark) = await Task.Run(() => BuildChunkIndexAsync(sourceFile, encoding, chunkSize)).ConfigureAwait(false);
            return new ChunkedTextDocument(sourceFile, encoding, chunks, cacheCapacity, hasByteOrderMark);
        }

        public async Task<string> GetChunkAsync(int index, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            ValidateChunkIndex(index);
            var content = await TryGetCachedChunkAsync(index, cancellationToken).ConfigureAwait(false);
            if (content != null) return content;

            await _readLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                content = await TryGetCachedChunkAsync(index, cancellationToken).ConfigureAwait(false);
                if (content != null) return content;

                // A viewport usually realizes adjacent items together. Decode them with
                // one file handle so the other item requests can use the cache.
                var count = Math.Min(Math.Min(3, _cacheCapacity), ChunkCount - index);
                var batch = new string[count];
                var largestChunk = 0;
                for (var offset = 0; offset < count; offset++)
                    largestChunk = Math.Max(largestChunk, _chunks[index + offset].Length);
                var buffer = new byte[largestChunk];
                using (var stream = await _sourceFile.OpenStreamForReadAsync().ConfigureAwait(false))
                {
                    for (var offset = 0; offset < count; offset++)
                    {
                        if (offset > 0)
                        {
                            if (cancellationToken.IsCancellationRequested) break;
                            if (await TryGetCachedChunkAsync(index + offset, cancellationToken).ConfigureAwait(false) != null) continue;
                        }
                        batch[offset] = await ReadChunkAsync(stream, index + offset, buffer, cancellationToken).ConfigureAwait(false);
                    }
                }

                await _cacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    ThrowIfDisposed();
                    for (var offset = count - 1; offset >= 0; offset--)
                    {
                        if (batch[offset] != null && !_cache.ContainsKey(index + offset))
                            _cache[index + offset] = _leastRecentlyUsed.AddFirst(new CachedChunk(index + offset, batch[offset]));
                    }
                    while (_cache.Count > _cacheCapacity)
                    {
                        _cache.Remove(_leastRecentlyUsed.Last.Value.Index);
                        _leastRecentlyUsed.RemoveLast();
                    }
                    return _modifiedChunks.TryGetValue(index, out var modified) ? modified : batch[0];
                }
                finally
                {
                    _cacheLock.Release();
                }
            }
            finally
            {
                _readLock.Release();
            }
        }

        private async Task<string> TryGetCachedChunkAsync(int index, CancellationToken cancellationToken)
        {
            await _cacheLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                if (_modifiedChunks.TryGetValue(index, out var modified)) return modified;
                if (!_cache.TryGetValue(index, out var cached)) return null;
                _leastRecentlyUsed.Remove(cached);
                _leastRecentlyUsed.AddFirst(cached);
                return cached.Value.Content;
            }
            finally
            {
                _cacheLock.Release();
            }
        }

        /// <summary>
        /// Replaces one loaded viewport chunk. Saving writes unmodified chunks directly from disk.
        /// </summary>
        public async Task ReplaceChunkAsync(int index, string content)
        {
            ThrowIfDisposed();
            ValidateChunkIndex(index);
            if (content == null) throw new ArgumentNullException(nameof(content));

            await _cacheLock.WaitAsync().ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                _modifiedChunks[index] = content;
                _editVersion++;
            }
            finally
            {
                _cacheLock.Release();
            }
        }

        internal async Task RevertChangesAsync()
        {
            await _cacheLock.WaitAsync().ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                _modifiedChunks.Clear();
                _editVersion++;
            }
            finally
            {
                _cacheLock.Release();
            }
        }

        /// <summary>
        /// Saves a chunked document without materializing the unmodified parts in memory.
        /// The destination must differ from the source so callers can replace it atomically.
        /// </summary>
        public async Task SaveAsAsync(StorageFile destinationFile)
        {
            ThrowIfDisposed();
            if (destinationFile == null) throw new ArgumentNullException(nameof(destinationFile));
            if (string.Equals(destinationFile.Path, _sourceFile.Path, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Save to a temporary file, then replace the source file.", nameof(destinationFile));
            }

            Dictionary<int, string> modifiedChunks;
            await _cacheLock.WaitAsync().ConfigureAwait(false);
            try
            {
                ThrowIfDisposed();
                modifiedChunks = new Dictionary<int, string>(_modifiedChunks);
            }
            finally
            {
                _cacheLock.Release();
            }

            using (var source = await _sourceFile.OpenStreamForReadAsync().ConfigureAwait(false))
            using (var destination = await destinationFile.OpenStreamForWriteAsync().ConfigureAwait(false))
            {
                destination.SetLength(0);
                var buffer = new byte[ReadBufferSize];
                for (var index = 0; index < _chunks.Count; index++)
                {
                    if (modifiedChunks.TryGetValue(index, out var content))
                    {
                        if (index == 0 && _hasByteOrderMark)
                        {
                            var preamble = _encoding.GetPreamble();
                            await destination.WriteAsync(preamble, 0, preamble.Length).ConfigureAwait(false);
                        }

                        var encoded = _encoding.GetBytes(content);
                        await destination.WriteAsync(encoded, 0, encoded.Length).ConfigureAwait(false);
                    }
                    else
                    {
                        await CopyChunkAsync(source, destination, _chunks[index], buffer).ConfigureAwait(false);
                    }
                }

                await destination.FlushAsync().ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            // A viewport read may still be completing when its tab is closed. Keep the
            // semaphore alive until those readers have released it.
            _cacheLock.Wait();
            try
            {
                if (_disposed) return;
                _disposed = true;
                _cache.Clear();
                _leastRecentlyUsed.Clear();
                _modifiedChunks.Clear();
            }
            finally
            {
                _cacheLock.Release();
            }
        }

        private async Task<string> ReadChunkAsync(Stream stream, int index, byte[] buffer, CancellationToken cancellationToken)
        {
            var chunk = _chunks[index];
            if (buffer.Length < chunk.Length) buffer = new byte[chunk.Length];
            if (stream.Position != chunk.Offset) stream.Position = chunk.Offset;
            await ReadExactlyAsync(stream, buffer, chunk.Length, cancellationToken).ConfigureAwait(false);
            var byteOffset = index == 0 && _hasByteOrderMark ? _encoding.GetPreamble().Length : 0;
            return _encoding.GetString(buffer, byteOffset, chunk.Length - byteOffset);
        }

        private static async Task<(IReadOnlyList<Chunk> Chunks, bool HasByteOrderMark)> BuildChunkIndexAsync(
            StorageFile file, Encoding encoding, int chunkSize)
        {
            var chunks = new List<Chunk>();
            var codePage = encoding.CodePage;
            var unitSize = codePage == 1200 || codePage == 1201 ? 2 : codePage == 12000 || codePage == 12001 ? 4 : 1;
            var littleEndian = codePage == 1200 || codePage == 12000;
            var utf8 = encoding is UTF8Encoding;
            var lineFeed = unitSize == 1 ? encoding.GetBytes("\n")[0] : (uint)'\n';
            var carriageReturn = unitSize == 1 ? encoding.GetBytes("\r")[0] : (uint)'\r';
            var preamble = encoding.GetPreamble();
            var hasByteOrderMark = preamble.Length > 0;
            var buffer = new byte[ReadBufferSize];
            var currentOffset = 0L;
            var position = 0L;
            var lineCount = 0;
            var lastLineEnd = 0L;
            var pendingCarriageReturn = false;
            uint previousBytes = 0;

            void EndChunk(long end)
            {
                chunks.Add(new Chunk(currentOffset, checked((int)(end - currentOffset)), lineCount));
                currentOffset = end;
                lineCount = 0;
            }

            void EndLine(long end)
            {
                lastLineEnd = end;
                if (++lineCount == MaximumLinesPerChunk) EndChunk(end);
            }

            using (var stream = await file.OpenStreamForReadAsync().ConfigureAwait(false))
            {
                int bytesRead;
                while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    var nextCr = -1;
                    var nextLf = -1;
                    for (var offset = 0; offset < bytesRead; offset++, position++)
                    {
                        if (position < preamble.Length && hasByteOrderMark)
                            hasByteOrderMark = preamble[(int)position] == buffer[offset];

                        if (unitSize == 1 && !pendingCarriageReturn && position >= preamble.Length && position - currentOffset < chunkSize)
                        {
                            if (nextCr < offset) nextCr = FindByte(buffer, (byte)carriageReturn, offset, bytesRead);
                            if (nextLf < offset) nextLf = FindByte(buffer, (byte)lineFeed, offset, bytesRead);
                            var skip = (int)Math.Min(Math.Min(nextCr, nextLf) - offset, currentOffset + chunkSize - position);
                            if (skip > 0)
                            {
                                offset += skip;
                                position += skip;
                                previousBytes = buffer[offset - 1];
                                if (offset == bytesRead) break;
                            }
                        }

                        var value = buffer[offset];
                        if (position - currentOffset >= chunkSize)
                        {
                            var boundary = lastLineEnd > currentOffset ? lastLineEnd :
                                position % unitSize == 0 && !pendingCarriageReturn &&
                                (!utf8 || (value & 0xC0) != 0x80) &&
                                (unitSize != 2 || (ReadCodeUnit(previousBytes, unitSize, littleEndian) & 0xFC00) != 0xD800)
                                    ? position : currentOffset;
                            if (boundary > currentOffset && boundary >= preamble.Length) EndChunk(boundary);
                        }

                        previousBytes = (previousBytes << 8) | value;
                        if ((position + 1) % unitSize != 0) continue;
                        var character = ReadCodeUnit(previousBytes, unitSize, littleEndian);
                        if (character == lineFeed) EndLine(position + 1);
                        else if (pendingCarriageReturn) EndLine(position + 1 - unitSize);
                        pendingCarriageReturn = character == carriageReturn;
                    }
                }
            }

            if (pendingCarriageReturn) EndLine(position - position % unitSize);
            if (position > currentOffset || chunks.Count == 0) EndChunk(position);
            return (chunks, hasByteOrderMark && position >= preamble.Length);
        }

        private static int FindByte(byte[] buffer, byte value, int offset, int length)
        {
            var index = Array.IndexOf(buffer, value, offset, length - offset);
            return index < 0 ? length : index;
        }

        private static uint ReadCodeUnit(uint bytes, int unitSize, bool littleEndian)
        {
            if (unitSize == 1) return bytes & 0xFF;
            if (unitSize == 2) return littleEndian ? ((bytes & 0xFF) << 8) | ((bytes >> 8) & 0xFF) : bytes & 0xFFFF;
            return littleEndian
                ? (bytes >> 24) | ((bytes >> 8) & 0xFF00) | ((bytes << 8) & 0xFF0000) | (bytes << 24)
                : bytes;
        }

        private static async Task CopyChunkAsync(Stream source, Stream destination, Chunk chunk, byte[] buffer)
        {
            if (source.Position != chunk.Offset) source.Position = chunk.Offset;
            var remaining = chunk.Length;
            while (remaining > 0)
            {
                var read = await source.ReadAsync(buffer, 0, Math.Min(buffer.Length, remaining)).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("The source file changed while it was being saved.");
                await destination.WriteAsync(buffer, 0, read).ConfigureAwait(false);
                remaining -= read;
            }
        }

        private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, int count, CancellationToken cancellationToken)
        {
            var offset = 0;
            while (offset < count)
            {
                var read = await stream.ReadAsync(buffer, offset, count - offset, cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("The source file changed while it was being read.");
                offset += read;
            }
        }

        private void ValidateChunkIndex(int index)
        {
            if (index < 0 || index >= _chunks.Count) throw new ArgumentOutOfRangeException(nameof(index));
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ChunkedTextDocument));
        }

        public struct ChunkInfo
        {
            public ChunkInfo(int index, long offset, int length, int lineBreaks)
            {
                Index = index;
                Offset = offset;
                Length = length;
                LineBreaks = lineBreaks;
            }

            public int Index { get; }

            public long Offset { get; }

            public int Length { get; }

            public int LineBreaks { get; }
        }

        private struct Chunk
        {
            public Chunk(long offset, int length, int lineBreaks)
            {
                Offset = offset;
                Length = length;
                LineBreaks = lineBreaks;
            }

            public long Offset { get; }

            public int Length { get; }

            public int LineBreaks { get; }
        }

        private sealed class CachedChunk
        {
            public CachedChunk(int index, string content)
            {
                Index = index;
                Content = content;
            }

            public int Index { get; }

            public string Content { get; }
        }
    }
}
