using Microsoft.Extensions.Logging;
using Soenneker.Extensions.Stream;
using Soenneker.Extensions.String;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.MemoryStream.Abstract;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.Contracts;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Utils.ExecutionContexts;

namespace Soenneker.Utils.File;

public sealed class FileUtil : IFileUtil
{
    private const int _copyBufferSize = 128 * 1024;
    private const int _textBufferSize = 16 * 1024;
    private const int _maxInitialLineCapacity = 4 * 1024;

    private static readonly EnumerationOptions _recursiveEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private static readonly FileStreamOptions _sequentialAsyncReadOptions = new()
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.Read,
        BufferSize = 1,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan
    };

    private static readonly FileStreamOptions _atomicWriteOptions = new()
    {
        Mode = FileMode.CreateNew,
        Access = FileAccess.Write,
        Share = FileShare.None,
        BufferSize = _textBufferSize,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan
    };

    private static readonly FileStreamOptions _directAtomicWriteOptions = new()
    {
        Mode = FileMode.CreateNew,
        Access = FileAccess.Write,
        Share = FileShare.None,
        BufferSize = 1,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan
    };

    private static readonly FileStreamOptions _openReadOptions = new()
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.Read,
        BufferSize = _copyBufferSize,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan
    };

    private static readonly FileStreamOptions _openWriteOptions = new()
    {
        Mode = FileMode.Create,
        Access = FileAccess.Write,
        Share = FileShare.None,
        BufferSize = _copyBufferSize,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan
    };

    // Predictable UTF-8 without BOM; also avoids repeatedly touching Encoding.UTF8 (minor).
    private static readonly Encoding _utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private static readonly Action<ILogger, string, string, Exception?> _logOperation =
        LoggerMessage.Define<string, string>(LogLevel.Debug, default, "{name} for {path}", new LogDefineOptions { SkipEnabledCheck = true });

    private readonly ILogger<FileUtil> _logger;
    private readonly IMemoryStreamUtil _memoryStreamUtil;

    public FileUtil(ILogger<FileUtil> logger, IMemoryStreamUtil memoryStreamUtil)
    {
        _logger = logger;
        _memoryStreamUtil = memoryStreamUtil;
    }

    public Task<string> Read(string path, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(Read), path, null);

        return System.IO.File.ReadAllTextAsync(path, cancellationToken);
    }

    public async ValueTask<string?> TryRead(string path, bool log = true, CancellationToken cancellationToken = default)
    {
        try
        {
            return await Read(path, log, cancellationToken)
                .NoSync();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            if (log && _logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning(e, "Could not read file {path}", path);

            return null;
        }
    }

    public async ValueTask<List<string>> ReadAsLines(string path, bool log = true, CancellationToken ct = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(ReadAsLines), path, null);

        (FileStream Stream, long ByteLength) setup = await ExecutionContextUtil.RunInlineOrOffload(static filePath => OpenReadWithLength(filePath), path, ct)
                                                                                   .NoSync();

        using FileStream stream = setup.Stream;
        var lines = new List<string>();

        await ReadLines(stream, setup.ByteLength, lines, null, false, false, ct).NoSync();
        return lines;
    }

    public Task<byte[]> ReadToBytes(string path, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(ReadToBytes), path, null);

        return System.IO.File.ReadAllBytesAsync(path, cancellationToken);
    }

    public async ValueTask<System.IO.MemoryStream> ReadToMemoryStream(string path, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(ReadToMemoryStream), path, null);

        (FileStream Stream, long Length) setup = await ExecutionContextUtil.RunInlineOrOffload(static filePath => OpenReadWithLength(filePath), path,
                                                          cancellationToken)
                                                      .NoSync();

        await using FileStream fs = setup.Stream;
        System.IO.MemoryStream ms = await _memoryStreamUtil.Get(cancellationToken)
                                                           .NoSync();

        try
        {
            // Never assume pooled streams are cleared.
            ms.Position = 0;
            ms.SetLength(0);

            if (setup.Length is > 0 and <= int.MaxValue)
            {
                var needed = (int)setup.Length;
                if (needed > ms.Capacity)
                    ms.Capacity = needed;
            }

            await fs.CopyToAsync(ms, _copyBufferSize, cancellationToken)
                    .NoSync();

            ms.ToStart();
            return ms;
        }
        catch
        {
            await ms.DisposeAsync().NoSync();
            throw;
        }
    }

    public Task Write(string path, string content, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(Write), path, null);

        return System.IO.File.WriteAllTextAsync(path, content, _utf8NoBom, cancellationToken);
    }

    public async ValueTask Write(string path, Stream source, bool log = true, CancellationToken ct = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(Write), path, null);

        FileStream dest = await ExecutionContextUtil.RunInlineOrOffload(static state =>
        {
            (string filePath, Stream input) = state;
            var options = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 1,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            };

            if (input.CanSeek)
            {
                long remaining = input.Length - input.Position;
                if (remaining > 0)
                    options.PreallocationSize = remaining;
            }

            return new FileStream(filePath, options);
        }, (filePath: path, input: source), ct).NoSync();

        await using (dest)
        {
            await source.CopyToAsync(dest, _copyBufferSize, ct)
                        .NoSync();
        }
    }

    public Task Write(string path, byte[] bytes, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(Write), path, null);

        return System.IO.File.WriteAllBytesAsync(path, bytes, cancellationToken);
    }

    public ValueTask WriteAtomically(string path, Func<Stream, CancellationToken, ValueTask> writer, bool log = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(writer);

        return WriteAtomicallyCore(path, writer, static (stream, callback, ct) => callback(stream, ct), log, cancellationToken);
    }

    public ValueTask WriteAtomically(string path, string content, bool log = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);

        return WriteAtomicallyCore(path, content, WriteUtf8, log, cancellationToken, _directAtomicWriteOptions);
    }

    private static async ValueTask WriteUtf8(Stream stream, string text, CancellationToken cancellationToken)
    {
        if (text.Length == 0)
            return;

        // Encode complete scalars into a bounded buffer, including replacement characters
        // for malformed UTF-16. Utf8.FromUtf16 leaves a partial scalar for the next chunk.
        byte[] buffer = ArrayPool<byte>.Shared.Rent(_utf8NoBom.GetMaxByteCount(Math.Min(_textBufferSize, text.Length)));
        try
        {
            int offset = 0;
            while (offset < text.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                System.Text.Unicode.Utf8.FromUtf16(text.AsSpan(offset), buffer, out int consumed, out int written);
                await stream.WriteAsync(buffer.AsMemory(0, written), cancellationToken).NoSync();
                offset += consumed;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public ValueTask WriteAtomically(string path, byte[] bytes, bool log = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(bytes);

        return WriteAtomicallyCore(path, bytes, static (stream, data, ct) =>
            data.Length == 0 ? ValueTask.CompletedTask : stream.WriteAsync(data, ct), log, cancellationToken, _directAtomicWriteOptions);
    }

    private async ValueTask WriteAtomicallyCore<TState>(string path, TState state, Func<Stream, TState, CancellationToken, ValueTask> writer, bool log,
        CancellationToken cancellationToken, FileStreamOptions? options = null)
    {
        string fullPath = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(fullPath)!;
        string temporaryPath = GetTemporarySiblingPath(fullPath);

        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(WriteAtomically), fullPath, null);

        bool committed = false;
        try
        {
            FileStream stream = await ExecutionContextUtil.RunInlineOrOffload(static state =>
            {
                if (!Directory.Exists(state.Directory))
                    Directory.CreateDirectory(state.Directory);

                return new FileStream(state.TemporaryPath, state.Options);
            }, (Directory: directory, TemporaryPath: temporaryPath, Options: options ?? _atomicWriteOptions), cancellationToken).NoSync();

            await using (stream)
            {
                await writer(stream, state, cancellationToken).NoSync();
            }

            cancellationToken.ThrowIfCancellationRequested();
            await ExecutionContextUtil.RunInlineOrOffload(static paths => CommitAtomicWrite(paths.TemporaryPath, paths.DestinationPath),
                (TemporaryPath: temporaryPath, DestinationPath: fullPath), cancellationToken).NoSync();
            committed = true;
        }
        finally
        {
            // A successful move consumed the temporary file; only failures need cleanup.
            if (!committed)
                await TryDelete(temporaryPath, log: false, CancellationToken.None).NoSync();
        }
    }

    private static void CommitAtomicWrite(string temporaryPath, string destinationPath)
    {
        // Move(overwrite: true) cannot replace a file with an active memory mapping on Windows.
        // Replace preserves existing readers while publishing the complete new file.
        if (System.IO.File.Exists(destinationPath))
        {
            System.IO.File.Replace(temporaryPath, destinationPath, destinationBackupFileName: null);
            return;
        }

        try
        {
            System.IO.File.Move(temporaryPath, destinationPath);
        }
        catch (IOException) when (System.IO.File.Exists(destinationPath))
        {
            // Another writer may have created the destination after the existence check.
            System.IO.File.Replace(temporaryPath, destinationPath, destinationBackupFileName: null);
        }
    }

    public Task WriteAllLines(string path, IEnumerable<string> lines, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(WriteAllLines), path, null);

        return System.IO.File.WriteAllLinesAsync(path, lines, _utf8NoBom, cancellationToken);
    }

    public Task Append(string path, string content, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(Append), path, null);

        return System.IO.File.AppendAllTextAsync(path, content, _utf8NoBom, cancellationToken);
    }

    public Task Append(string path, IEnumerable<string> lines, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(Append), path, null);

        return System.IO.File.AppendAllLinesAsync(path, lines, _utf8NoBom, cancellationToken);
    }

    public async ValueTask Copy(string srcPath, string dstPath, bool log = true, CancellationToken ct = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("{name} {src} -> {dst}", nameof(Copy), srcPath, dstPath);

        (FileStream Source, FileStream Destination) streams = await ExecutionContextUtil.RunInlineOrOffload(static state =>
        {
            (string sourcePath, string destinationPath) = state;
            string? directory = Path.GetDirectoryName(destinationPath);

            if (directory.HasContent())
                Directory.CreateDirectory(directory);

            var source = new FileStream(sourcePath, _sequentialAsyncReadOptions);

            try
            {
                var destination = new FileStream(destinationPath, new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = 1,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                    PreallocationSize = source.Length
                });

                return (source, destination);
            }
            catch
            {
                source.Dispose();
                throw;
            }
        }, (sourcePath: srcPath, destinationPath: dstPath), ct).NoSync();

        await using FileStream src = streams.Source;
        await using FileStream dst = streams.Destination;

        await src.CopyToAsync(dst, _copyBufferSize, ct)
                 .NoSync();
    }

    public async ValueTask Move(string sourcePath, string destinationPath, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("{name} start from {source} to {dest} ...", nameof(Move), sourcePath, destinationPath);

        try
        {
            // Same-volume moves are metadata-only and avoid opening, buffering,
            // copying, and deleting the file. Overwrite matches the old copy path.
            await ExecutionContextUtil.RunInlineOrOffload(static s =>
                                      {
                                          (string source, string destination) = ((string Source, string Destination))s;
                                          string? parent = Path.GetDirectoryName(destination);
                                          if (parent.HasContent())
                                              Directory.CreateDirectory(parent);

                                          CommitAtomicWrite(source, destination);
                                      }, (sourcePath, destinationPath), cancellationToken)
                                      .NoSync();
        }
        catch (IOException)
        {
            if (!await Exists(sourcePath, cancellationToken).NoSync())
                throw;

            // Some filesystems cannot perform a native cross-volume move. Copy to
            // the destination directory first so a failed copy cannot truncate an
            // existing destination file.
            string temporaryPath = $"{destinationPath}.{Guid.NewGuid()}.tmp";

            try
            {
                await Copy(sourcePath, temporaryPath, log: false, cancellationToken)
                    .NoSync();

                cancellationToken.ThrowIfCancellationRequested();
                await ExecutionContextUtil.RunInlineOrOffload(static state =>
                {
                    (string temporary, string destination) = state;
                    CommitAtomicWrite(temporary, destination);
                }, (temporary: temporaryPath, destination: destinationPath), cancellationToken).NoSync();

                await Delete(sourcePath, ignoreMissing: false, log: false, cancellationToken)
                    .NoSync();
            }
            finally
            {
                await TryDelete(temporaryPath, log: false, CancellationToken.None).NoSync();
            }
        }
    }

    public ValueTask Delete(string path, bool ignoreMissing = true, bool log = true, CancellationToken ct = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("{name} start for {path} ...", nameof(Delete), path);

        // No closure: state passed in.
        return ExecutionContextUtil.RunInlineOrOffload(static s =>
        {
            (string p, bool ignore) = ((string Path, bool Ignore))s;

            // File.Delete is already a no-op for a missing file. Avoid a separate
            // metadata lookup for the overwhelmingly common ignore-missing path.
            if (ignore)
            {
                System.IO.File.Delete(p);
                return;
            }

            if (!System.IO.File.Exists(p))
                throw new FileNotFoundException("File not found", p);

            System.IO.File.Delete(p);
        }, (path, ignoreMissing), ct);
    }

    public ValueTask<bool> Exists(string path, CancellationToken ct = default) =>
        ExecutionContextUtil.RunInlineOrOffload(static s => System.IO.File.Exists(s), path, ct);

    public async ValueTask CopyRecursively(string sourceDir, string destinationDir, bool log = true, CancellationToken ct = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("{name} {source} -> {dest}", nameof(CopyRecursively), sourceDir, destinationDir);

        var files = new FileSystemEnumerable<(string Source, string Target)>(sourceDir, (ref FileSystemEntry entry) =>
        {
            string source = entry.ToFullPath();
            int offset = entry.RootDirectory.Length;
            if (!Path.EndsInDirectorySeparator(entry.RootDirectory))
                offset++;

            return (source, Path.Join(destinationDir, source.AsSpan(offset)));
        }, _recursiveEnumerationOptions)
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory
        };

        int dop = await ExecutionContextUtil.RunInlineOrOffload(static state => GetCopyDegreeOfParallelism(state.Source, state.Destination),
            (Source: sourceDir, Destination: destinationDir), ct).NoSync();

        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = ct },
                          (file, token) => Copy(file.Source, file.Target, log: false, token))
                      .NoSync();
    }

    public ValueTask<long?> GetSize(string path, CancellationToken ct = default) =>
        ExecutionContextUtil.RunInlineOrOffload(static s =>
        {
            var fi = new FileInfo(s);
            return fi.Exists ? fi.Length : (long?)null;
        }, path, ct);

    public ValueTask<DateTimeOffset?> GetLastModified(string path, CancellationToken ct = default) =>
        ExecutionContextUtil.RunInlineOrOffload(static s =>
        {
            var fi = new FileInfo(s);
            return fi.Exists ? fi.LastWriteTimeUtc : (DateTimeOffset?)null;
        }, path, ct);

    public ValueTask<bool> DeleteIfExists(string path, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("{name} start for {path} …", nameof(DeleteIfExists), path);

        return ExecutionContextUtil.RunInlineOrOffload(static s =>
        {
            if (!System.IO.File.Exists(s))
                return false;

            System.IO.File.Delete(s);
            return true;
        }, path, cancellationToken);
    }

    public async ValueTask<bool> TryDeleteIfExists(string path, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Trying to delete {path} if it exists …", path);

        try
        {
            // Keep the existence check and deletion in one offload operation.
            return await DeleteIfExists(path, log: false, cancellationToken).NoSync();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (log && _logger.IsEnabled(LogLevel.Error))
                _logger.LogError(ex, "Exception deleting {path}", path);

            return false;
        }
    }

    public ValueTask DeleteAll(string directory, bool log = true, CancellationToken ct = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("{name} start for {directory} ...", nameof(DeleteAll), directory);

        return ExecutionContextUtil.RunInlineOrOffload(static s =>
        {
            (string dir, CancellationToken token) = ((string Directory, CancellationToken Token))s;

            foreach (string file in Directory.EnumerateFiles(dir))
            {
                token.ThrowIfCancellationRequested();
                System.IO.File.Delete(file);
            }
        }, (directory, ct), ct);
    }

    public async ValueTask<bool> TryDeleteAll(string directory, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Trying to delete all files in {directory} ...", directory);

        try
        {
            await DeleteAll(directory, log: false, cancellationToken)
                .NoSync();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (log && _logger.IsEnabled(LogLevel.Error))
                _logger.LogError(ex, "Exception deleting all files in {directory}", directory);

            return false;
        }
    }

    public async ValueTask<bool> TryRemoveReadonlyAndArchiveAttributesFromAll(string directory, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Trying to remove readonly/archive attributes from {directory} ...", directory);

        try
        {
            await ExecutionContextUtil.RunInlineOrOffload(static s =>
                                      {
                                          (string dir, CancellationToken token) = ((string Directory, CancellationToken Token))s;

                                          var entries = new FileSystemEnumerable<AttributeEntry>(dir, static (ref FileSystemEntry entry) =>
                                              new AttributeEntry(entry.ToFullPath(), entry.Attributes), _recursiveEnumerationOptions)
                                          {
                                              ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory &&
                                                  (entry.Attributes & (FileAttributes.ReadOnly | FileAttributes.Archive)) != 0
                                          };

                                          foreach (AttributeEntry entry in entries)
                                          {
                                              token.ThrowIfCancellationRequested();

                                              FileAttributes attrs = entry.Attributes;
                                              FileAttributes updated = attrs & ~(FileAttributes.ReadOnly | FileAttributes.Archive);

                                              System.IO.File.SetAttributes(entry.Path, updated);
                                          }
                                      }, (directory, cancellationToken), cancellationToken)
                                      .NoSync();

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (log && _logger.IsEnabled(LogLevel.Error))
                _logger.LogError(ex, "Exception removing readonly/archive attributes in {directory}", directory);

            return false;
        }
    }

    private static string RenamedPath(string path, ReadOnlySpan<char> oldValue, ReadOnlySpan<char> newValue)
    {
        ReadOnlySpan<char> name = Path.GetFileName(path.AsSpan());
        int length = checked(name.Length + name.Count(oldValue) * (newValue.Length - oldValue.Length));
        char[]? rented = null;
        Span<char> destination = length <= 256 ? stackalloc char[length] : (rented = ArrayPool<char>.Shared.Rent(length));
        try
        {
            int written = 0;
            int index;
            while ((index = name.IndexOf(oldValue)) >= 0)
            {
                name[..index].CopyTo(destination[written..]);
                written += index;
                newValue.CopyTo(destination[written..]);
                written += newValue.Length;
                name = name[(index + oldValue.Length)..];
            }
            name.CopyTo(destination[written..]);
            return Path.Join(Path.GetDirectoryName(path.AsSpan()), destination[..length]);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<char>.Shared.Return(rented);
        }
    }

    public ValueTask RenameAllInDirectoryRecursively(string directory, string oldValue, string newValue, bool log = true, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(oldValue))
            throw new ArgumentException("oldValue must be non-empty", nameof(oldValue));

        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("{name} {old} -> {new} in {directory} ...", nameof(RenameAllInDirectoryRecursively), oldValue, newValue, directory);

        return ExecutionContextUtil.RunInlineOrOffload(static s =>
        {
            (string dir, string oldVal, string newVal, CancellationToken token) = ((string Directory, string OldValue, string NewValue, CancellationToken Token))s;

            // Filter names before materializing paths and collect matching directories in the same pass.
            var matches = new FileSystemEnumerable<(string Path, bool IsDirectory)>(dir,
                static (ref FileSystemEntry entry) => (entry.ToSpecifiedFullPath(), entry.IsDirectory), _recursiveEnumerationOptions)
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                {
                    token.ThrowIfCancellationRequested();
                    return entry.FileName.Contains(oldVal.AsSpan(), StringComparison.Ordinal);
                }
            };

            var directories = new List<string>();
            foreach (var entry in matches)
            {
                if (entry.IsDirectory)
                    directories.Add(entry.Path);
                else
                    System.IO.File.Move(entry.Path, RenamedPath(entry.Path, oldVal, newVal), overwrite: false);
            }

            // Rename descendants before their ancestors.
            directories.Sort(static (a, b) => b.Length.CompareTo(a.Length));

            foreach (string subdir in directories)
            {
                token.ThrowIfCancellationRequested();

                string dest = RenamedPath(subdir, oldVal, newVal);

                Directory.Move(subdir, dest);
            }
        }, (directory, oldValue, newValue, ct), ct);
    }

    public ValueTask SetLastWriteTimeUtc(string path, DateTime dateTimeUtc, CancellationToken ct = default) =>
        ExecutionContextUtil.RunInlineOrOffload(static s =>
        {
            (string p, DateTime dt) = ((string Path, DateTime Dt))s;
            System.IO.File.SetLastWriteTimeUtc(p, dt);
        }, (path, dateTimeUtc), ct);

    public async ValueTask<bool> TryDelete(string path, bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Trying to delete {path} …", path);

        try
        {
            await Delete(path, ignoreMissing: true, log: false, cancellationToken)
                .NoSync();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (log && _logger.IsEnabled(LogLevel.Error))
                _logger.LogError(ex, "Exception deleting {path}", path);

            return false;
        }
    }

    public async ValueTask<HashSet<string>> ReadToHashSet(string path, IEqualityComparer<string>? comparer = null, bool trim = true, bool ignoreEmpty = true,
        bool log = true, CancellationToken cancellationToken = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(ReadToHashSet), path, null);

        comparer ??= StringComparer.Ordinal;
        (FileStream Stream, long ByteLength) setup = await ExecutionContextUtil.RunInlineOrOffload(static filePath => OpenReadWithLength(filePath), path,
                                                               cancellationToken)
                                                           .NoSync();

        using FileStream stream = setup.Stream;
        var set = new HashSet<string>(comparer);

        await ReadLines(stream, setup.ByteLength, null, set, trim, ignoreEmpty, cancellationToken).NoSync();
        return set;
    }

    private static async ValueTask ReadLines(FileStream stream, long length, List<string>? lines, HashSet<string>? set,
        bool trim, bool ignoreEmpty, CancellationToken cancellationToken)
    {
        int blockSize = (int)Math.Clamp(length, 128, _textBufferSize);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(blockSize);
        char[] buffer = ArrayPool<char>.Shared.Rent(blockSize + 1);
        StreamReader? reader = null;
        try
        {
            HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup = default;
            set?.TryGetAlternateLookup(out lookup);
            Decoder decoder = _utf8NoBom.GetDecoder();

            // Keep an unfinished line at the front. Search only newly decoded characters.
            int pending = 0;
            bool firstBlock = true;
            bool skipLineFeed = false;
            while (true)
            {
                int read;
                if (reader is null)
                {
                    int size = await stream.ReadAsync(bytes.AsMemory(0, blockSize), cancellationToken).NoSync();

                    // Preserve StreamReader's BOM detection, including UTF-16 and UTF-32.
                    int skip = firstBlock && bytes.AsSpan(0, size).StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
                    if (firstBlock && size > 0 && skip == 0 && bytes[0] is (0x00 or 0xFF or 0xFE or 0xEF))
                    {
                        stream.Position = 0;
                        reader = new StreamReader(stream, _utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: blockSize, leaveOpen: true);
                        continue;
                    }

                    read = decoder.GetChars(bytes.AsSpan(skip, size - skip), buffer.AsSpan(pending), flush: size == 0);
                    if (size != 0 && read == 0)
                    {
                        firstBlock = false;
                        continue;
                    }
                }
                else
                {
                    read = await reader.ReadAsync(buffer.AsMemory(pending), cancellationToken).NoSync();
                }

                if (read == 0)
                {
                    if (pending != 0)
                        AddLine(buffer.AsSpan(0, pending), lines, set, lookup, trim, ignoreEmpty);
                    return;
                }

                int end = pending + read;
                int start = skipLineFeed && buffer[0] == '\n' ? 1 : 0;
                int search = Math.Max(start, pending);
                if (pending < read && end - start >= 64 && (lines is not null || lookup.Set is not null))
                {
                    int consumed = AddRepeatedLines(buffer.AsSpan(start, end - start), lines, lookup, trim, ignoreEmpty);
                    if (consumed != 0)
                    {
                        start += consumed;
                        search = start;
                    }
                }

                int sampled = 0;
                skipLineFeed = false;
                while (search < end)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int offset = buffer.AsSpan(search, end - search).IndexOfAny('\r', '\n');
                    if (offset < 0)
                        break;

                    int separator = search + offset;
                    AddLine(buffer.AsSpan(start, separator - start), lines, set, lookup, trim, ignoreEmpty);
                    start = separator + 1;
                    // Estimate capacity from actual line density. Repeated set entries and
                    // long single lines should not reserve thousands of unused slots.
                    if (firstBlock && ++sampled == 32)
                    {
                        int capacity = (int)Math.Min(length / Math.Max(1, start / sampled), _maxInitialLineCapacity);
                        lines?.EnsureCapacity(capacity);
                        if (set is { Count: >= 24 })
                            set.EnsureCapacity(capacity);
                    }

                    if (buffer[separator] == '\r')
                    {
                        if (start == end)
                            skipLineFeed = true;
                        else if (buffer[start] == '\n')
                            start++;
                    }

                    search = start;
                }

                firstBlock = false;
                pending = end - start;
                // A partial UTF-8 scalar can contribute one extra character on the next read.
                int needed = reader is null ? blockSize + 1 : 1;
                if (buffer.Length - pending < needed)
                {
                    char[] larger = ArrayPool<char>.Shared.Rent(checked(pending + needed));
                    buffer.AsSpan(start, pending).CopyTo(larger);
                    ArrayPool<char>.Shared.Return(buffer);
                    buffer = larger;
                }
                else if (pending > 0 && start > 0)
                {
                    buffer.AsSpan(start, pending).CopyTo(buffer);
                }
            }
        }
        finally
        {
            reader?.Dispose();
            ArrayPool<byte>.Shared.Return(bytes);
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private static void AddLine(ReadOnlySpan<char> line, List<string>? lines, HashSet<string>? set,
        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup, bool trim, bool ignoreEmpty)
    {
        if (lines is not null)
        {
            lines.Add(line.ToString());
            return;
        }

        if (trim)
            line = line.Trim();
        if (ignoreEmpty && line.IsEmpty)
            return;

        if (lookup.Set is not null)
            lookup.Add(line);
        else
            set!.Add(line.ToString());
    }

    // Check once per block for a run of identical complete lines. Include the terminator
    // in the stride so a partially decoded line or CRLF at the boundary stays in the normal loop.
    private static int AddRepeatedLines(ReadOnlySpan<char> block, List<string>? lines,
        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup, bool trim, bool ignoreEmpty)
    {
        int end = block.IndexOfAny('\r', '\n');
        if (end < 0)
            return 0;

        int stride = end + 1;
        if (block[end] == '\r' && stride < block.Length && block[stride] == '\n')
            stride++;

        int copies = 1 + block[stride..].CommonPrefixLength(block) / stride;
        if (copies < 3)
            return 0;

        int consumed = copies * stride;
        if (block[consumed - 1] == '\r' && (consumed == block.Length || block[consumed] == '\n'))
        {
            consumed -= stride;
            copies--;
        }

        if (lines is null)
        {
            AddLine(block[..end], null, lookup.Set, lookup, trim, ignoreEmpty);
            return consumed;
        }

        string line = block[..end].ToString();
        int start = lines.Count;
        if (start == 0)
            lines.EnsureCapacity((int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)copies));

        CollectionsMarshal.SetCount(lines, checked(start + copies));
        CollectionsMarshal.AsSpan(lines)[start..].Fill(line);
        return consumed;
    }

    public ValueTask<DirectoryInfo> CreateDirectory(string path, CancellationToken ct = default) =>
        ExecutionContextUtil.RunInlineOrOffload(static s => Directory.CreateDirectory(s), path, ct);

    public async ValueTask<HashSet<string>?> TryReadToHashSet(string path, IEqualityComparer<string>? comparer = null, bool trim = true,
        bool ignoreEmpty = true, bool log = true, CancellationToken cancellationToken = default)
    {
        try
        {
            return await ReadToHashSet(path, comparer, trim, ignoreEmpty, log, cancellationToken)
                .NoSync();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (log && _logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning(ex, "Could not read file {path} to HashSet", path);

            return null;
        }
    }

    [Pure]
    public ValueTask<string[]> GetAllFileNamesInDirectoryRecursively(string directory, bool log = true, CancellationToken ct = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Getting all files from directory ({directory}) recursively...", directory);

        return ExecutionContextUtil.RunInlineOrOffload(static s =>
        {
            (string dir, CancellationToken token) = ((string Directory, CancellationToken Token))s;

            string[] buffer = ArrayPool<string>.Shared.Rent(256);
            var count = 0;

            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*", _recursiveEnumerationOptions))
                {
                    token.ThrowIfCancellationRequested();

                    if (count == buffer.Length)
                    {
                        string[] larger = ArrayPool<string>.Shared.Rent(checked(buffer.Length * 2));
                        Array.Copy(buffer, larger, count);
                        ArrayPool<string>.Shared.Return(buffer, clearArray: true);
                        buffer = larger;
                    }

                    buffer[count++] = file;
                }

                if (count == 0)
                    return Array.Empty<string>();

                var result = new string[count];
                Array.Copy(buffer, result, count);
                return result;
            }
            finally
            {
                ArrayPool<string>.Shared.Return(buffer, clearArray: true);
            }
        }, (directory, ct), ct);
    }

    public ValueTask<List<FileInfo>> GetAllFileInfoInDirectoryRecursivelySafe(string directory, bool log = true, CancellationToken ct = default)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("Getting all FileInfos in {directory} recursively...", directory);

        return ExecutionContextUtil.RunInlineOrOffload(static s =>
        {
            (string dir, CancellationToken token) = ((string Directory, CancellationToken Token))s;

            var list = new List<FileInfo>();

            try
            {
                var files = new FileSystemEnumerable<FileInfo>(dir, static (ref entry) => (FileInfo)entry.ToFileSystemInfo(), _recursiveEnumerationOptions)
                {
                    ShouldIncludePredicate = static (ref entry) => !entry.IsDirectory
                };
                foreach (FileInfo file in files)
                {
                    token.ThrowIfCancellationRequested();
                    list.Add(file);
                }
            }
            catch (Exception e) when (e is DirectoryNotFoundException or UnauthorizedAccessException or PathTooLongException)
            {
                // Can't log here (static delegate). Caller can log after await if desired.
            }

            return list;
        }, (directory, ct), ct);
    }

    public FileStream OpenRead(string path, bool log = true)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(OpenRead), path, null);

        return new FileStream(path, _openReadOptions);
    }

    public FileStream OpenWrite(string path, bool log = true)
    {
        if (log && _logger.IsEnabled(LogLevel.Debug))
            _logOperation(_logger, nameof(OpenWrite), path, null);

        string? dir = Path.GetDirectoryName(path);

        if (dir.HasContent())
            Directory.CreateDirectory(dir);

        return new FileStream(path, _openWriteOptions);
    }

    private static (FileStream Stream, long Length) OpenReadWithLength(string path)
    {
        // CopyToAsync supplies its own pooled buffer, so a second FileStream
        // buffer only adds memory and an extra copy.
        var stream = new FileStream(path, _sequentialAsyncReadOptions);

        try
        {
            return (stream, stream.Length);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static string GetTemporarySiblingPath(string fullPath)
    {
        int directoryLength = fullPath.LastIndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + 1;
        var state = (FullPath: fullPath, DirectoryLength: directoryLength, Id: Guid.NewGuid());

        // One final string instead of separate file-name, formatted-name, and
        // Path.Combine results.
        return string.Create(fullPath.Length + 38, state, static (destination, value) =>
        {
            value.FullPath.AsSpan(0, value.DirectoryLength).CopyTo(destination);
            destination[value.DirectoryLength] = '.';
            value.FullPath.AsSpan(value.DirectoryLength).CopyTo(destination[(value.DirectoryLength + 1)..]);

            int suffixStart = value.FullPath.Length + 1;
            destination[suffixStart] = '.';
            value.Id.TryFormat(destination[(suffixStart + 1)..], out int charsWritten, "N");
            ".tmp".AsSpan().CopyTo(destination[(suffixStart + 1 + charsWritten)..]);
        });
    }

    private static int GetCopyDegreeOfParallelism(string sourceDirectory, string destinationDirectory)
    {
        try
        {
            DriveType sourceType = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(sourceDirectory))!).DriveType;
            DriveType destinationType = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(destinationDirectory))!).DriveType;

            if (sourceType is DriveType.Removable or DriveType.CDRom || destinationType is DriveType.Removable or DriveType.CDRom)
                return 1;

            if (sourceType == DriveType.Network || destinationType == DriveType.Network)
                return 2;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Unknown and virtual filesystems use the conservative default below.
        }

        return Math.Min(8, Math.Max(2, Environment.ProcessorCount / 2));
    }

    private readonly record struct AttributeEntry(string Path, FileAttributes Attributes);
}
