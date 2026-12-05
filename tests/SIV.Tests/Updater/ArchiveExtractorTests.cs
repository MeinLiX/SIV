using System.IO.Compression;
using System.Text;
using SIV.Updater;
using Xunit;

namespace SIV.Tests.Updater;

public sealed class ArchiveExtractorTests : IDisposable
{
    private readonly string _tempDir;

    public ArchiveExtractorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "siv-updater-zip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void ExtractZipSafely_ValidArchive_ExtractsAllEntriesCleanly()
    {
        var zipPath = CreateZip(
            ("SIV.exe", "launcher-bytes", 0),
            ("runtime/SIV.App.exe", "app-bytes", 0x8000 << 16),
            ("runtime/data/info.txt", "nested-info", 0));

        var stageDir = Path.Combine(_tempDir, "stage-ok");
        ArchiveExtractor.ExtractZipSafely(zipPath, stageDir);

        Assert.Equal("launcher-bytes", File.ReadAllText(Path.Combine(stageDir, "SIV.exe")));
        Assert.Equal("app-bytes", File.ReadAllText(Path.Combine(stageDir, "runtime", "SIV.App.exe")));
        Assert.Equal("nested-info", File.ReadAllText(Path.Combine(stageDir, "runtime", "data", "info.txt")));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("runtime/../../escape.txt")]
    [InlineData("/rooted/file.txt")]
    [InlineData(@"\windows\rooted.dll")]
    [InlineData("C:drive-relative.txt")]
    [InlineData("runtime/file.txt:Zone.Identifier")]
    [InlineData("runtime/CON.txt")]
    [InlineData("runtime/NUL")]
    [InlineData("runtime/COM1.dll")]
    [InlineData("runtime/trailing-dot.")]
    [InlineData("runtime/trailing-space ")]
    [InlineData("runtime./nested.txt")]
    public void ExtractZipSafely_RejectsUnsafeEntryPaths(string maliciousEntry)
    {
        var zipPath = CreateZip((maliciousEntry, "bad", 0));
        var stageDir = Path.Combine(_tempDir, "stage-" + Guid.NewGuid().ToString("N"));

        Assert.Throws<InvalidOperationException>(() => ArchiveExtractor.ExtractZipSafely(zipPath, stageDir));
    }

    [Fact]
    public void ExtractZipSafely_RejectsNullByteInEntryPath()
    {
        var zipPath = CreateZip(("runtime/bad\0name.txt", "bad", 0));
        var stageDir = Path.Combine(_tempDir, "stage-null");

        Assert.Throws<InvalidOperationException>(() => ArchiveExtractor.ExtractZipSafely(zipPath, stageDir));
    }

    [Theory]
    [InlineData(0xA000 << 16)] // Unix symlink
    [InlineData(0x1000 << 16)] // Unix FIFO
    [InlineData(0x2000 << 16)] // Unix char device
    [InlineData(0x6000 << 16)] // Unix block device
    [InlineData(0xC000 << 16)] // Unix socket
    public void ExtractZipSafely_RejectsUnixSymlinksAndSpecialNodes(int externalAttributes)
    {
        var zipPath = CreateZip(("runtime/special", "target", externalAttributes));
        var stageDir = Path.Combine(_tempDir, "stage-" + Guid.NewGuid().ToString("N"));

        Assert.Throws<InvalidOperationException>(() => ArchiveExtractor.ExtractZipSafely(zipPath, stageDir));
    }

    [Fact]
    public void ExtractZipSafely_RejectsCaseCollidingDuplicateEntries()
    {
        var zipPath = CreateZip(
            ("runtime/App.dll", "first", 0),
            ("runtime/app.dll", "second", 0));
        var stageDir = Path.Combine(_tempDir, "stage-dup");

        var ex = Assert.Throws<InvalidOperationException>(() => ArchiveExtractor.ExtractZipSafely(zipPath, stageDir));
        Assert.Contains("duplicate or case-colliding", ex.Message);
    }

    [Fact]
    public void ExtractZipSafely_RejectsZipBombsByEntryCountAndExtractedSize()
    {
        var manyEntriesZip = CreateZip(
            ("a.txt", "1", 0),
            ("b.txt", "2", 0),
            ("c.txt", "3", 0));

        var exCount = Assert.Throws<InvalidOperationException>(() =>
            ArchiveExtractor.ExtractZipSafely(manyEntriesZip, Path.Combine(_tempDir, "stage-count"), maxEntries: 2));
        Assert.Contains("too many entries", exCount.Message);

        var largeZip = CreateZip(("big.bin", new string('A', 2048), 0));
        var exSize = Assert.Throws<InvalidOperationException>(() =>
            ArchiveExtractor.ExtractZipSafely(largeZip, Path.Combine(_tempDir, "stage-size"), maxExtractedBytes: 1024));
        Assert.Contains("maximum allowed uncompressed size", exSize.Message);
    }

    private string CreateZip(params (string Name, string Content, int ExternalAttributes)[] entries)
    {
        var zipPath = Path.Combine(_tempDir, $"test-{Guid.NewGuid():N}.zip");
        using var fs = File.Create(zipPath);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create);

        foreach (var (name, content, externalAttributes) in entries)
        {
            var entry = archive.CreateEntry(name);
            entry.ExternalAttributes = externalAttributes;
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(content);
        }

        return zipPath;
    }
}
