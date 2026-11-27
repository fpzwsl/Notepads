# Runs the production document code with a minimal StorageFile adapter, without
# a UWP SDK. This checks storage/indexing behavior, not native XAML rendering.
[CmdletBinding()]
param(
    [string]$SamplePath = (Join-Path $PSScriptRoot '..\盗天真传.txt'),
    [switch]$CompareWithGitHead,
    [string]$GitPath
)

$ErrorActionPreference = 'Stop'
$documentSource = Get-Content (Join-Path $PSScriptRoot '..\src\Notepads\Utilities\ChunkedTextDocument.cs') -Raw
$testSource = @'
namespace Windows.Storage
{
    public sealed class StorageFile
    {
        public string Path { get; }
        public StorageFile(string path) { Path = path; }
        public System.Threading.Tasks.Task<FileProperties> GetBasicPropertiesAsync() =>
            System.Threading.Tasks.Task.FromResult(new FileProperties { Size = (ulong)new System.IO.FileInfo(Path).Length });
        public System.Threading.Tasks.Task<System.IO.Stream> OpenStreamForReadAsync() =>
            System.Threading.Tasks.Task.FromResult<System.IO.Stream>(System.IO.File.OpenRead(Path));
        public System.Threading.Tasks.Task<System.IO.Stream> OpenStreamForWriteAsync() =>
            System.Threading.Tasks.Task.FromResult<System.IO.Stream>(System.IO.File.Open(Path, System.IO.FileMode.OpenOrCreate));
    }
    public sealed class FileProperties { public ulong Size { get; set; } }
}

namespace Notepads.DocumentTests
{
    using System;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Text;
    using System.Threading.Tasks;
    using Notepads.Utilities;
    using Windows.Storage;

    public static class Runner
    {
        private static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        private static async Task VerifyAsync(string path, Encoding encoding, string expected, int chunkSize)
        {
            using (var document = await ChunkedTextDocument.CreateAsync(new StorageFile(path), encoding, chunkSize, 2))
            {
                var combined = new StringBuilder();
                long offset = 0;
                for (var index = 0; index < document.ChunkCount; index++)
                {
                    var info = document.GetChunkInfo(index);
                    Check(info.Offset == offset, "Gap or overlap in chunk index");
                    Check(info.Length <= chunkSize + 8, "Unbounded chunk");
                    offset += info.Length;
                    var chunk = await document.GetChunkAsync(index);
                    Check(chunk.Count(c => c == '\n') <= 128, "Too many lines in a chunk");
                    Check(chunk.Length == 0 || !char.IsLowSurrogate(chunk[0]), "Split UTF-16 pair");
                    Check(index == 0 || !(combined.Length > 0 && combined[combined.Length - 1] == '\r' && chunk.StartsWith("\n")),
                        "Split CRLF: " + path + ", " + encoding.WebName + ", size " + chunkSize + ", offset " + info.Offset);
                    combined.Append(chunk);
                }
                Check(offset == new FileInfo(path).Length, "Index does not cover file");
                Check(combined.ToString() == expected, "Decoded text differs from source");
                Check(!document.HasUnsavedChanges, "Reading marked document modified");

                var destination = new StorageFile(path + ".saved");
                await document.SaveAsAsync(destination);
                Check(File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(destination.Path)), "Unmodified save changed bytes/BOM");

                var first = await document.GetChunkAsync(0);
                var edited = "修改😀\r\n" + first;
                // ASCII intentionally exercises only characters representable by its encoding.
                if (encoding.IsSingleByte) edited = "edited\r\n" + first;
                await document.ReplaceChunkAsync(0, edited);
                for (var index = 1; index < document.ChunkCount; index++) await document.GetChunkAsync(index);
                Check(await document.GetChunkAsync(0) == edited, "Modified chunk lost during cache eviction");
                Check(document.HasUnsavedChanges, "Edit not marked modified");
                await document.SaveAsAsync(destination);
                Check(File.ReadAllText(destination.Path, encoding) == edited + expected.Substring(first.Length), "Edited save corrupted text");
            }
        }

        public static async Task<string> RunAsync(string samplePath)
        {
            var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Notepads-ChunkTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var count = 0;
            var report = new StringBuilder();
            try
            {
                var encodings = new Encoding[] {
                    new UTF8Encoding(false, true), new UTF8Encoding(true, true),
                    new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true),
                    new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true), Encoding.ASCII
                };
                foreach (var encoding in encodings)
                {
                    var unit = encoding.IsSingleByte ? "abcXYZ" : "中文😀𠮷abc";
                    var cases = new[] {
                        "", string.Concat(Enumerable.Repeat(unit + "\r\n", 500)),
                        string.Concat(Enumerable.Repeat(unit + "\n", 500)),
                        string.Concat(Enumerable.Repeat(unit + "\r", 500)),
                        string.Concat(Enumerable.Repeat(unit, 20000)),
                        new string('\n', 20000), new string('a', 16383) + "\r\n" + unit,
                        "a\n" + new string('b', 20000) + "\r\n" + unit
                    };
                    foreach (var content in cases)
                    {
                        var path = System.IO.Path.Combine(folder, "case-" + count++ + ".txt");
                        File.WriteAllText(path, content, encoding);
                        await VerifyAsync(path, encoding, content, 16 * 1024);
                        // Small odd boundaries exercise code units and surrogate pairs.
                        await VerifyAsync(path, encoding, content, 31);
                    }
                }
                report.AppendLine("PASS: " + count + " fixtures, default and odd chunk boundaries, cache eviction, editing and byte-exact saves.");

                if (File.Exists(samplePath))
                {
                    var watch = Stopwatch.StartNew();
                    using (var document = await ChunkedTextDocument.CreateAsync(new StorageFile(samplePath), new UTF8Encoding(false, true)))
                    {
                        var first = await document.GetChunkAsync(0);
                        watch.Stop();
                        report.AppendLine(string.Format("Sample: {0:N2} MiB, {1} chunks; index + first chunk: {2} ms; first chunk: {3} chars / {4} LF.",
                            document.FileSize / 1048576.0, document.ChunkCount, watch.ElapsedMilliseconds, first.Length, first.Count(c => c == '\n')));
                    }
                    // Work on a copy; the user's source is never modified.
                    var copy = System.IO.Path.Combine(folder, "sample.txt");
                    File.Copy(samplePath, copy);
                    await VerifyAsync(copy, new UTF8Encoding(false, true), File.ReadAllText(samplePath), 16 * 1024);
                    report.AppendLine("PASS: complete sample decoded without loss; unmodified and edited saves verified.");
                }

                var disposePath = System.IO.Path.Combine(folder, "dispose.txt");
                File.WriteAllText(disposePath, new string('a', 50000));
                var disposedDocument = await ChunkedTextDocument.CreateAsync(new StorageFile(disposePath), new UTF8Encoding(false));
                var read = disposedDocument.GetChunkAsync(0);
                disposedDocument.Dispose();
                try { await read; } catch (ObjectDisposedException) { }
                disposedDocument.Dispose();
                try
                {
                    await disposedDocument.GetChunkAsync(0);
                    throw new Exception("Disposed document accepted a new read");
                }
                catch (ObjectDisposedException) { }
                report.AppendLine("PASS: disposal during reading and repeated disposal.");
                return report.ToString();
            }
            finally
            {
                foreach (var file in Directory.EnumerateFiles(folder)) File.Delete(file);
                Directory.Delete(folder);
            }
        }
    }
}
'@

$comparisonSource = ''
if ($CompareWithGitHead) {
    if (-not $GitPath) {
        $gitCommand = Get-Command git -ErrorAction SilentlyContinue
        if ($gitCommand) { $GitPath = $gitCommand.Source }
        else {
            $gitCandidates = @(
                (Join-Path $env:ProgramFiles 'Git\cmd\git.exe'),
                (Join-Path $env:ProgramFiles 'Sublime Merge\Git\cmd\git.exe')
            )
            $GitPath = $gitCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        }
    }
    if (-not $GitPath) { throw 'Git was not found. Pass -GitPath with the path to git.exe.' }
    $repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
    $baselineSource = (& $GitPath -C $repoRoot show 'HEAD:src/Notepads/Utilities/ChunkedTextDocument.cs') -join [Environment]::NewLine
    if ($LASTEXITCODE -ne 0) { throw 'Could not read the baseline document code from Git HEAD.' }
    $baselineCommit = & $GitPath -C $repoRoot rev-parse --short HEAD
    Write-Output "Baseline: Git HEAD $baselineCommit; modified: current working tree."
    Write-Output 'Timing excludes native UI rendering and encoding detection. Warm-up, then median of 5 alternating runs.'
    $baselineSource = $baselineSource.Replace('namespace Notepads.Utilities', 'namespace Notepads.BaselineUtilities')
    $comparisonSource = $baselineSource + @'

namespace Notepads.DocumentTests
{
    public static class Comparison
    {
        public static async System.Threading.Tasks.Task<string> RunAsync(string path)
        {
            var oldTimes = new System.Collections.Generic.List<double>();
            var newTimes = new System.Collections.Generic.List<double>();
            int oldChars = 0, oldLines = 0, oldChunks = 0;
            int newChars = 0, newLines = 0, newChunks = 0;
            for (var run = 0; run < 6; run++)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                using (var doc = await Notepads.BaselineUtilities.ChunkedTextDocument.CreateAsync(
                    new Windows.Storage.StorageFile(path), new System.Text.UTF8Encoding(false, true)))
                {
                    var first = await doc.GetChunkAsync(0);
                    watch.Stop();
                    if (run > 0) oldTimes.Add(watch.Elapsed.TotalMilliseconds);
                    oldChars = first.Length;
                    oldLines = System.Linq.Enumerable.Count(first, c => c == '\n');
                    oldChunks = doc.ChunkCount;
                }
                watch.Restart();
                using (var doc = await Notepads.Utilities.ChunkedTextDocument.CreateAsync(
                    new Windows.Storage.StorageFile(path), new System.Text.UTF8Encoding(false, true)))
                {
                    var first = await doc.GetChunkAsync(0);
                    watch.Stop();
                    if (run > 0) newTimes.Add(watch.Elapsed.TotalMilliseconds);
                    newChars = first.Length;
                    newLines = System.Linq.Enumerable.Count(first, c => c == '\n');
                    newChunks = doc.ChunkCount;
                }
            }
            oldTimes.Sort();
            newTimes.Sort();
            return string.Format(
                "Version     Index+first median(ms)   First chunk chars   First chunk LF   Total chunks\n" +
                "Git HEAD    {0,22:F1}   {1,17}   {2,14}   {3,12}\n" +
                "Modified    {4,22:F1}   {5,17}   {6,14}   {7,12}\n" +
                "First chunk handed to native TextBox: {8:F1}x fewer characters, {9:F1}x fewer LF. This is NOT a measured UI speedup.",
                oldTimes[2], oldChars, oldLines, oldChunks,
                newTimes[2], newChars, newLines, newChunks,
                (double)oldChars / newChars, (double)oldLines / newLines);
        }
    }
}
'@
}

Add-Type -TypeDefinition ($documentSource + [Environment]::NewLine + $testSource + [Environment]::NewLine + $comparisonSource)
[Notepads.DocumentTests.Runner]::RunAsync([IO.Path]::GetFullPath($SamplePath)).GetAwaiter().GetResult()
if ($CompareWithGitHead) {
    [Notepads.DocumentTests.Comparison]::RunAsync([IO.Path]::GetFullPath($SamplePath)).GetAwaiter().GetResult()
    'Sample SHA256: ' + (Get-FileHash -LiteralPath $SamplePath -Algorithm SHA256).Hash
}
