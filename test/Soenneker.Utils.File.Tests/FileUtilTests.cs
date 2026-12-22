using AwesomeAssertions;
using Soenneker.Tests.HostedUnit;
using Soenneker.Utils.File.Abstract;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Threading.Tasks;
using Soenneker.Utils.Path;
using System.Threading;


namespace Soenneker.Utils.File.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public class FileUtilTests : HostedUnitTest
{
    private readonly IFileUtil _fileUtil;
    private readonly PathUtil _pathUtil = new();

    public FileUtilTests(Host host) : base(host)
    {
        _fileUtil = Resolve<IFileUtil>(true);
    }

    private async ValueTask<string> Setup(CancellationToken cancellationToken = default)
    {
        string path = await _pathUtil.GetRandomTempFilePath("txt", cancellationToken);

        const string content = "Test file content";
        await System.IO.File.WriteAllTextAsync(path, content, cancellationToken);

        return path;
    }

    [Test]
    [Arguments("\r")]
    [Arguments("\n")]
    [Arguments("\r\n")]
    public async ValueTask Repeated_lines_preserve_terminators_across_blocks(string separator, CancellationToken cancellationToken)
    {
        string path = System.IO.Path.GetTempFileName();
        try
        {
            string text = string.Concat(Enumerable.Repeat("foo" + separator, 8192)) + "\nfoo\r\nlast";
            await System.IO.File.WriteAllTextAsync(path, text, cancellationToken);
            List<string> lines = await _fileUtil.ReadAsLines(path, cancellationToken: cancellationToken);
            lines.Should().Equal(System.IO.File.ReadAllLines(path));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Test]
    public async ValueTask Unicode_preambles_and_repeated_lines_preserve_content(CancellationToken cancellationToken)
    {
        string path = System.IO.Path.GetTempFileName();
        try
        {
            foreach (System.Text.Encoding encoding in new[] {System.Text.Encoding.UTF8, System.Text.Encoding.Unicode, System.Text.Encoding.BigEndianUnicode, System.Text.Encoding.UTF32})
            {
                const string text = "\u03b1\r\n\u03b1\n\r\n\u03b2";
                await System.IO.File.WriteAllTextAsync(path, text, encoding, cancellationToken);
                List<string> lines = await _fileUtil.ReadAsLines(path, cancellationToken: cancellationToken);
                lines.Should().Equal("\u03b1", "\u03b1", "", "\u03b2");
                HashSet<string> set = await _fileUtil.ReadToHashSet(path, ignoreEmpty: false, cancellationToken: cancellationToken);
                set.SetEquals(["\u03b1", "", "\u03b2"]).Should().BeTrue();
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Test]
    public async ValueTask Reads_split_utf8_and_incomplete_final_scalars(CancellationToken cancellationToken)
    {
        string path = System.IO.Path.GetTempFileName();
        try
        {
            string first = new string('a', 16383) + "\U0001F600";
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(first + "\r\n  next  \nend");
            await System.IO.File.WriteAllBytesAsync(path, [..bytes, 0xE2, 0x82], cancellationToken);

            List<string> lines = await _fileUtil.ReadAsLines(path, cancellationToken: cancellationToken);
            lines.Should().Equal(first, "  next  ", "end\uFFFD");
            HashSet<string> set = await _fileUtil.ReadToHashSet(path, cancellationToken: cancellationToken);
            set.SetEquals([first, "next", "end\uFFFD"]).Should().BeTrue();
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Test]
    public async ValueTask BlockBoundariesPreserveCrLfAndLongLines(CancellationToken cancellationToken)
    {
        string path = System.IO.Path.GetTempFileName();
        try
        {
            string text = new string('x', 16383) + "\r\n\r  Alpha  \nalpha\r\n" + new string('y', 70000) + "\n\nlast";
            await System.IO.File.WriteAllTextAsync(path, text, cancellationToken);
            string[] expected = System.IO.File.ReadAllLines(path);
            List<string> lines = await _fileUtil.ReadAsLines(path, cancellationToken: cancellationToken);
            lines.Should().Equal(expected);

            HashSet<string> unique = await _fileUtil.ReadToHashSet(path, StringComparer.OrdinalIgnoreCase, cancellationToken: cancellationToken);
            unique.Should().BeEquivalentTo(new[] { expected[0], "Alpha", expected[4], "last" });

            HashSet<string> raw = await _fileUtil.ReadToHashSet(path, trim: false, ignoreEmpty: false, cancellationToken: cancellationToken);
            raw.SetEquals(expected).Should().BeTrue();
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Test]
    public async ValueTask AtomicTextUsesBomlessUtf8AcrossBufferBoundaries(CancellationToken cancellationToken)
    {
        string path = System.IO.Path.GetTempFileName();
        try
        {
            string text = new string('a', 65535) + "\U0001F680\uD800";
            await _fileUtil.WriteAtomically(path, text, cancellationToken: cancellationToken);
            byte[] actual = await System.IO.File.ReadAllBytesAsync(path, cancellationToken);
            actual.AsSpan().SequenceEqual(System.Text.Encoding.UTF8.GetBytes(text)).Should().BeTrue();
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Test]
    public async ValueTask ReadFile_ShouldReturnFileContent(CancellationToken cancellationToken)
    {
        string path = await Setup(cancellationToken);

        const string expectedContent = "Test file content";

        string content = await _fileUtil.Read(path, cancellationToken: cancellationToken);

        content.Should().Be(expectedContent);
    }

    [Test]
    public async ValueTask TryReadFile_WhenFileExists_ShouldReturnFileContent(CancellationToken cancellationToken)
    {
        string path = await Setup(cancellationToken);

        const string expectedContent = "Test file content";

        string? content = await _fileUtil.TryRead(path, cancellationToken: cancellationToken);

        content.Should().Be(expectedContent);
    }

    [Test]
    public async ValueTask TryReadFile_WhenFileDoesNotExist_ShouldReturnNull(CancellationToken cancellationToken)
    {
        string path = await _pathUtil.GetRandomTempFilePath("txt", cancellationToken);

        string? content = await _fileUtil.TryRead(path, cancellationToken: cancellationToken);

        content.Should().BeNull();
    }

    [Test]
    public async ValueTask WriteAllLines_ShouldWriteAllLinesToFile(CancellationToken cancellationToken)
    {
        string path = await _pathUtil.GetRandomTempFilePath("txt", cancellationToken);

        var lines = new List<string> {"Line 1", "Line 2", "Line 3"};

        await _fileUtil.WriteAllLines(path, lines, cancellationToken: cancellationToken);

        string[]? writtenLines = await System.IO.File.ReadAllLinesAsync(path, cancellationToken);
        writtenLines.Should().BeEquivalentTo(lines);
    }

    [Test]
    public async ValueTask ReadFileToBytes_ShouldReturnFileContentAsBytes(CancellationToken cancellationToken)
    {
        string path = await Setup(cancellationToken);

        const string expectedContent = "Test file content";
        byte[]? expectedBytes = expectedContent.Select(c => (byte) c).ToArray();

        byte[]? contentBytes = await _fileUtil.ReadToBytes(path, cancellationToken: cancellationToken);

        contentBytes.Should().BeEquivalentTo(expectedBytes);
    }

    [Test]
    public async ValueTask ReadFileToMemoryStream_ShouldReturnFileContentAsMemoryStream(CancellationToken cancellationToken)
    {
        string path = await Setup(cancellationToken);

        const string expectedContent = "Test file content";

        using System.IO.MemoryStream? memoryStream = await _fileUtil.ReadToMemoryStream(path, cancellationToken: cancellationToken);
        using var reader = new StreamReader(memoryStream);

        string content = await reader.ReadToEndAsync(cancellationToken);

        content.Should().Be(expectedContent);
    }

    [Test]
    public async ValueTask ReadFileAsLines_ShouldReturnFileContentAsList(CancellationToken cancellationToken)
    {
        string path = await _pathUtil.GetRandomTempFilePath("txt", cancellationToken);
        var lines = new List<string> {"Line 1", "Line 2", "Line 3"};

        await _fileUtil.WriteAllLines(path, lines, cancellationToken: cancellationToken);

        var expectedContent = new List<string> {"Line 1", "Line 2", "Line 3"};

        List<string> content = await _fileUtil.ReadAsLines(path, cancellationToken: cancellationToken);

        content.Should().BeEquivalentTo(expectedContent);
    }

    [Test]
    public async ValueTask WriteFile_ShouldWriteContentToFile(CancellationToken cancellationToken)
    {
        string path = await _pathUtil.GetRandomTempFilePath("txt", cancellationToken);
        const string content = "Test content to write";

        await _fileUtil.Write(path, content, cancellationToken: cancellationToken);

        string writtenContent = await System.IO.File.ReadAllTextAsync(path, cancellationToken);
        writtenContent.Should().Be(content);
    }

    [Test]
    public async ValueTask WriteFile_WithStream_ShouldWriteStreamContentToFile(CancellationToken cancellationToken)
    {
        string path = await _pathUtil.GetRandomTempFilePath("txt", cancellationToken);
        const string content = "Test content to write with stream";
        using var stream = new System.IO.MemoryStream();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(content);
        await writer.FlushAsync(cancellationToken);
        stream.Position = 0;

        await _fileUtil.Write(path, stream, cancellationToken: cancellationToken);

        string? writtenContent = await System.IO.File.ReadAllTextAsync(path, cancellationToken);
        writtenContent.Should().Be(content);
    }

    [Test]
    public async ValueTask WriteFile_WithStream_ShouldOffloadSynchronousSetupFromSynchronizationContext(CancellationToken cancellationToken)
    {
        string path = await _pathUtil.GetRandomTempFilePath("txt", cancellationToken);
        await using var stream = new SynchronizationContextTrackingStream(System.Text.Encoding.UTF8.GetBytes("content"));
        SynchronizationContext? previous = SynchronizationContext.Current;
        ValueTask write;

        try
        {
            SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            write = _fileUtil.Write(path, stream, log: false, cancellationToken);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        await write;

        stream.WasInspectedOnSynchronizationContext.Should().BeFalse();
    }

    [Test]
    public async ValueTask WriteFile_WithByteArray_ShouldWriteByteArrayToFile(CancellationToken cancellationToken)
    {
        string path = await _pathUtil.GetRandomTempFilePath("txt", cancellationToken);
        const string content = "Test content to write with byte array";
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(content);

        await _fileUtil.Write(path, bytes, cancellationToken: cancellationToken);

        string? writtenContent = await System.IO.File.ReadAllTextAsync(path, cancellationToken);
        writtenContent.Should().Be(content);
    }

    [Test]
    public async ValueTask WriteAtomically_ShouldReplaceDestination(CancellationToken cancellationToken)
    {
        string path = await _pathUtil.GetRandomTempFilePath("txt", cancellationToken);
        await System.IO.File.WriteAllTextAsync(path, "old", cancellationToken);

        await _fileUtil.WriteAtomically(path, "new", log: false, cancellationToken);

        (await System.IO.File.ReadAllTextAsync(path, cancellationToken)).Should().Be("new");
    }

    [Test]
    public async ValueTask WriteAtomically_WhenWriterFails_ShouldPreserveDestination(CancellationToken cancellationToken)
    {
        string path = await _pathUtil.GetRandomTempFilePath("txt", cancellationToken);
        await System.IO.File.WriteAllTextAsync(path, "old", cancellationToken);
        var failed = false;

        try
        {
            await _fileUtil.WriteAtomically(path, (_, _) => throw new InvalidOperationException("Expected failure"), log: false,
                cancellationToken);
        }
        catch (InvalidOperationException)
        {
            failed = true;
        }

        failed.Should().BeTrue();
        (await System.IO.File.ReadAllTextAsync(path, cancellationToken)).Should().Be("old");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async ValueTask AtomicReplacement_ShouldPreserveMappedReaders(bool move, CancellationToken cancellationToken)
    {
        string directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"mapped-file-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(directory);
        string destination = System.IO.Path.Combine(directory, "destination.txt");
        string source = System.IO.Path.Combine(directory, "source.txt");
        try
        {
            await System.IO.File.WriteAllTextAsync(destination, "old", cancellationToken);
            using (var stream = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var mapping = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true))
            using (MemoryMappedViewAccessor view = mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read))
            {
                if (move)
                {
                    await System.IO.File.WriteAllTextAsync(source, "new content", cancellationToken);
                    await _fileUtil.Move(source, destination, log: false, cancellationToken);
                    System.IO.File.Exists(source).Should().BeFalse();
                }
                else
                    await _fileUtil.WriteAtomically(destination, "new content", log: false, cancellationToken);

                (await System.IO.File.ReadAllTextAsync(destination, cancellationToken)).Should().Be("new content");
                view.ReadByte(0).Should().Be((byte)'o');
                view.ReadByte(1).Should().Be((byte)'l');
                view.ReadByte(2).Should().Be((byte)'d');
                Directory.GetFiles(directory).Should().ContainSingle();
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async ValueTask WriteAtomically_CancellationBeforeReplacement_ShouldPreserveDestination(CancellationToken cancellationToken)
    {
        string directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"atomic-cancel-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(directory);
        string destination = System.IO.Path.Combine(directory, "destination.txt");
        try
        {
            await System.IO.File.WriteAllTextAsync(destination, "old", cancellationToken);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Func<Task> write = async () => await _fileUtil.WriteAtomically(destination, async (stream, token) =>
            {
                await stream.WriteAsync(new byte[] { 1, 2, 3 }, token);
                cancellation.Cancel();
            }, log: false, cancellation.Token);

            await write.Should().ThrowAsync<OperationCanceledException>();
            (await System.IO.File.ReadAllTextAsync(destination, cancellationToken)).Should().Be("old");
            Directory.GetFiles(directory).Should().ContainSingle();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async ValueTask Move_ShouldOverwriteDestinationAndDeleteSource(CancellationToken cancellationToken)
    {
        string source = await _pathUtil.GetRandomTempFilePath("txt", cancellationToken);
        string destination = await _pathUtil.GetRandomTempFilePath("txt", cancellationToken);
        await System.IO.File.WriteAllTextAsync(source, "source", cancellationToken);
        await System.IO.File.WriteAllTextAsync(destination, "destination", cancellationToken);

        await _fileUtil.Move(source, destination, log: false, cancellationToken);

        System.IO.File.Exists(source).Should().BeFalse();
        (await System.IO.File.ReadAllTextAsync(destination, cancellationToken)).Should().Be("source");
    }

    [Test]
    public async ValueTask GetAllFileNamesInDirectoryRecursively_ShouldReturnEveryFile(CancellationToken cancellationToken)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"file-util-tests-{System.Guid.NewGuid():N}");

        try
        {
            string child = System.IO.Path.Combine(root, "child");
            System.IO.Directory.CreateDirectory(child);
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(root, "one.txt"), "one", cancellationToken);
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(child, "two.txt"), "two", cancellationToken);

            string[] files = await _fileUtil.GetAllFileNamesInDirectoryRecursively(root, log: false, cancellationToken);

            files.Should().HaveCount(2);
        }
        finally
        {
            if (System.IO.Directory.Exists(root))
                System.IO.Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async ValueTask RenameAll_ShouldRenameNestedMatchesAndKeepOtherEntries(CancellationToken cancellationToken)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"file-util-tests-{Guid.NewGuid():N}");
        try
        {
            string nested = System.IO.Path.Combine(root, "old-parent", "unchanged", "old-child");
            System.IO.Directory.CreateDirectory(nested);
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(nested, "old-file.txt"), "renamed", cancellationToken);
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(nested, "keep.txt"), "kept", cancellationToken);
            await _fileUtil.RenameAllInDirectoryRecursively(root, "old", "new", false, cancellationToken);
            string renamed = System.IO.Path.Combine(root, "new-parent", "unchanged", "new-child");
            (await System.IO.File.ReadAllTextAsync(System.IO.Path.Combine(renamed, "new-file.txt"), cancellationToken)).Should().Be("renamed");
            (await System.IO.File.ReadAllTextAsync(System.IO.Path.Combine(renamed, "keep.txt"), cancellationToken)).Should().Be("kept");
        }
        finally
        {
            if (System.IO.Directory.Exists(root))
                System.IO.Directory.Delete(root, true);
        }
    }

    [Test]
    public async ValueTask FileInfoEnumeration_ShouldIncludeNestedMetadataAndAllowRefresh(CancellationToken cancellationToken)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"file-util-tests-{Guid.NewGuid():N}");
        try
        {
            string nested = System.IO.Path.Combine(root, "nested");
            System.IO.Directory.CreateDirectory(nested);
            string path = System.IO.Path.Combine(nested, "file.bin");
            await System.IO.File.WriteAllBytesAsync(path, new byte[17], cancellationToken);
            var files = await _fileUtil.GetAllFileInfoInDirectoryRecursivelySafe(root, false, cancellationToken);
            FileInfo info = files.Should().ContainSingle().Subject;
            info.FullName.Should().Be(path);
            info.Length.Should().Be(17);
            await System.IO.File.WriteAllBytesAsync(path, new byte[29], cancellationToken);
            info.Refresh();
            info.Length.Should().Be(29);
            (await _fileUtil.GetAllFileInfoInDirectoryRecursivelySafe(System.IO.Path.Combine(root, "missing"), false, cancellationToken)).Should().BeEmpty();
        }
        finally
        {
            if (System.IO.Directory.Exists(root))
                System.IO.Directory.Delete(root, true);
        }
    }

    [Test]
    public async ValueTask RemoveAttributes_ShouldPreserveOtherAttributesAndUnchangedFiles(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return;
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"file-util-tests-{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(root);
        string changed = System.IO.Path.Combine(root, "changed.txt");
        string unchanged = System.IO.Path.Combine(root, "unchanged.txt");
        try
        {
            await System.IO.File.WriteAllTextAsync(changed, "changed", cancellationToken);
            await System.IO.File.WriteAllTextAsync(unchanged, "unchanged", cancellationToken);
            System.IO.File.SetAttributes(changed, FileAttributes.ReadOnly | FileAttributes.Archive | FileAttributes.Hidden);
            System.IO.File.SetAttributes(unchanged, FileAttributes.Normal);
            (await _fileUtil.TryRemoveReadonlyAndArchiveAttributesFromAll(root, false, cancellationToken)).Should().BeTrue();
            System.IO.File.GetAttributes(changed).Should().Be(FileAttributes.Hidden);
            System.IO.File.GetAttributes(unchanged).Should().Be(FileAttributes.Normal);
        }
        finally
        {
            if (System.IO.File.Exists(changed))
                System.IO.File.SetAttributes(changed, FileAttributes.Normal);
            System.IO.Directory.Delete(root, true);
        }
    }

    private sealed class SynchronizationContextTrackingStream(byte[] buffer) : System.IO.MemoryStream(buffer)
    {
        public bool WasInspectedOnSynchronizationContext { get; private set; }

        public override long Length
        {
            get
            {
                RecordSynchronizationContext();
                return base.Length;
            }
        }

        public override long Position
        {
            get
            {
                RecordSynchronizationContext();
                return base.Position;
            }
            set => base.Position = value;
        }

        private void RecordSynchronizationContext()
        {
            if (SynchronizationContext.Current is not null)
                WasInspectedOnSynchronizationContext = true;
        }
    }
}

