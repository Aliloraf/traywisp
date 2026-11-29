using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Plugins;
using TrayWisp.Runtime.Tests.Plugins;
using TrayWisp.Runtime.Trust;
using Xunit;

namespace TrayWisp.Runtime.Tests.Trust;

// Source review: the displayed source and the fingerprint come from the same reads of the same validated handle, with the
// inspection's own path rules, limits and cancellation; and an approval of a review approves exactly those bytes or nothing.
[SupportedOSPlatform("windows")]
public sealed class PluginSourceReviewTests : IDisposable
{
    private readonly TrustTestEnvironment _env = TrustTestEnvironment.Create();

    private static CancellationToken Token => TrustTestEnvironment.Token;

    public void Dispose() => _env.Dispose();

    private static PluginId Id(string value) => PluginId.Create(value);

    private PluginSourceReview Review(string id, TrustTestHooks? hooks = null, CancellationToken? token = null) =>
        _env.Service(hooks: hooks).ReviewSource(_env.Root, Id(id), token ?? Token);

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Fact]
    public void AReviewShowsTheCompleteSourceWithTheFingerprintOfItsBytes()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("Write-Output 'x'\r\n\tif ($true) { }\r\n");
        string path = _env.WriteBytes("work/Clock.5m.ps1", bytes);

        PluginSourceReview review = Review("WORK/clock.5m.ps1");

        Assert.Equal(PluginSourceReviewStatus.Reviewable, review.Status);
        Assert.Equal(Sha256(bytes), review.Plugin!.Fingerprint.Value);
        Assert.Equal(bytes.Length, review.Plugin.ContentLength);
        Assert.Equal(path, review.ValidatedFilePath);
        Assert.Equal("Write-Output 'x'\n\tif ($true) { }\n", review.Text!.DisplayText);
        Assert.Equal(PluginSourceEncoding.Utf8, review.Encoding);
        Assert.Empty(review.Diagnostics);

        // The same file, the same answer from an ordinary inspection; and reviewing created and approved nothing.
        Assert.Equal(review.Plugin, _env.Service().Inspect(_env.Root, Id("work/clock.5m.ps1"), Token).Plugin);
        Assert.False(Directory.Exists(_env.StoreDirectory));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(64 * 1024)]
    [InlineData((64 * 1024) + 1)]
    [InlineData(PluginTrustService.MaxReviewBytes - 1)]
    [InlineData(PluginTrustService.MaxReviewBytes)]
    public void FilesUpToTheLimitAreShownInFull(int length)
    {
        byte[] bytes = Lines(length);
        _env.WriteBytes("a.py", bytes);
        PluginSourceReview review = Review("a.py");
        Assert.Equal(PluginSourceReviewStatus.Reviewable, review.Status);
        Assert.Equal(Encoding.ASCII.GetString(bytes), review.Text!.DisplayText);
        Assert.Equal(Sha256(bytes), review.Plugin!.Fingerprint.Value);
    }

    [Theory]
    [InlineData(PluginTrustService.MaxReviewBytes + 1)]
    [InlineData(3 * PluginTrustService.MaxReviewBytes)]
    public void LargerFilesAreFingerprintedButNotShownAtAll(int length)
    {
        byte[] bytes = Lines(length);
        _env.WriteBytes("a.py", bytes);
        PluginSourceReview review = Review("a.py");
        Assert.Equal(PluginSourceReviewStatus.TooLarge, review.Status);
        Assert.Null(review.Text);
        Assert.Equal(Sha256(bytes), review.Plugin!.Fingerprint.Value);
        Assert.Equal(TrustDiagnosticCode.SourceTooLargeToReview, Assert.Single(review.Diagnostics).Code);

        // The command line's way stays open.
        Assert.Equal(PluginApprovalStatus.Approved, _env.Service().Approve(_env.Root, Id("a.py"), review.Plugin.Fingerprint, Token).Status);
    }

    [Fact]
    public void TheCaptureIsBoundedByTheBytesReadNotByAnyReportedLength()
    {
        var capture = new SourceCapture(10);
        capture.Append(new byte[6]);
        capture.Append(new byte[4]);
        Assert.False(capture.Overflowed);
        Assert.Equal(10, capture.Bytes.Length);
        capture.Append(new byte[1]);
        Assert.True(capture.Overflowed);
        Assert.Equal(0, capture.Bytes.Length);
        capture.Append(new byte[1]);
        Assert.Equal(0, capture.Bytes.Length);
    }

    [Fact]
    public void FilesBeyondTheFingerprintLimitAreUnavailable()
    {
        using (FileStream file = File.Create(_env.PluginPath("big.py")))
        {
            file.SetLength(PluginTrustService.MaxPluginFileBytes + 1);
        }

        PluginSourceReview review = Review("big.py");
        Assert.Equal(PluginSourceReviewStatus.PluginUnavailable, review.Status);
        Assert.Null(review.Plugin);
        Assert.Equal(TrustDiagnosticCode.FileTooLarge, Assert.Single(review.Diagnostics).Code);
    }

    [Fact]
    public void BinaryMalformedAndAmbiguousFilesAreNotShown()
    {
        _env.WriteBytes("binary.ps1", [0x4D, 0x5A, 0x00, 0x01]);
        _env.WriteBytes("malformed.py", [0x61, 0xFF]);
        _env.Write("ambiguous.ps1", "'caf\u00E9'");
        _env.Write("declared.py", "# coding: utf-7\n");
        (string Id, PluginSourceProblem Problem, TrustDiagnosticCode Code)[] cases =
        [
            ("binary.ps1", PluginSourceProblem.Binary, TrustDiagnosticCode.SourceNotReviewable),
            ("malformed.py", PluginSourceProblem.MalformedEncoding, TrustDiagnosticCode.SourceNotReviewable),
            ("ambiguous.ps1", PluginSourceProblem.AmbiguousEncoding, TrustDiagnosticCode.SourceEncodingNotReviewable),
            ("declared.py", PluginSourceProblem.UnsupportedEncoding, TrustDiagnosticCode.SourceEncodingNotReviewable),
        ];
        foreach ((string id, PluginSourceProblem problem, TrustDiagnosticCode code) in cases)
        {
            PluginSourceReview review = Review(id);
            Assert.Equal(PluginSourceReviewStatus.NotReviewable, review.Status);
            Assert.Equal(problem, review.Problem);
            Assert.Null(review.Text);
            Assert.Equal(Sha256(File.ReadAllBytes(_env.PluginPath(id))), review.Plugin!.Fingerprint.Value);
            Assert.Equal(code, Assert.Single(review.Diagnostics).Code);
        }
    }

    [Fact]
    public void UnsafePathsCollisionsAndMissingFilesAreRejectedAsByAnInspection()
    {
        Directory.CreateDirectory(Path.Combine(_env.Base, "outside"));
        File.WriteAllText(Path.Combine(_env.Base, "outside", "evil.ps1"), "x");
        _env.Write("hidden.ps1", "x");
        File.SetAttributes(_env.PluginPath("hidden.ps1"), FileAttributes.Hidden);

        Assert.Equal(PluginSourceReviewStatus.PluginUnavailable, Review("missing.ps1").Status);
        Assert.Equal(PluginSourceReviewStatus.UnsafePath, Review("hidden.ps1").Status);
        Assert.Equal(PluginSourceReviewStatus.UnsafePath, _env.Service().ReviewSource(@"relative\path", Id("a.ps1"), Token).Status);
        Assert.Equal(PluginSourceReviewStatus.UnsafePath, _env.Service().ReviewSource(@"\\server\share", Id("a.ps1"), Token).Status);
        Assert.Equal(PluginSourceReviewStatus.UnsafePath, _env.Service().ReviewSource(_env.Base, Id("plugins/hidden.ps1"), Token).Status);

        if (TemporaryDirectory.TryCreateJunction(Path.Combine(_env.Root, "link"), Path.Combine(_env.Base, "outside")))
        {
            PluginSourceReview review = Review("link/evil.ps1");
            Assert.Equal(PluginSourceReviewStatus.UnsafePath, review.Status);
            Assert.Null(review.Text);
            Assert.Null(review.Plugin);
        }

        if (TemporaryDirectory.TryCreateFileSymbolicLink(_env.PluginPath("linked.ps1"), Path.Combine(_env.Base, "outside", "evil.ps1")))
        {
            Assert.Equal(PluginSourceReviewStatus.UnsafePath, Review("linked.ps1").Status);
        }
    }

    [Fact]
    public void CaseCollisionsAreRejected()
    {
        string directory = Directory.CreateDirectory(Path.Combine(_env.Root, "cased")).FullName;
        Assert.SkipUnless(TemporaryDirectory.TryMakeCaseSensitive(directory), "Case-sensitive directories are not available.");
        File.WriteAllText(Path.Combine(directory, "a.ps1"), "x");
        File.WriteAllText(Path.Combine(directory, "A.ps1"), "y");
        PluginSourceReview review = Review("cased/a.ps1");
        Assert.Equal(PluginSourceReviewStatus.UnsafePath, review.Status);
        Assert.Equal(TrustDiagnosticCode.IdentityCollision, Assert.Single(review.Diagnostics).Code);
    }

    [Fact]
    public void TheFileCannotBeWrittenReplacedOrDeletedWhileItIsReviewed()
    {
        _env.Write("a.ps1", "original");
        string path = _env.PluginPath("a.ps1");
        int attempts = 0;
        PluginSourceReview review = Review("a.ps1", new TrustTestHooks
        {
            ChunkHashed = _ =>
            {
                attempts++;
                Assert.Throws<IOException>(() => File.WriteAllText(path, "replaced"));
                Assert.Throws<IOException>(() => File.Move(path, path + ".moved"));
                Assert.ThrowsAny<Exception>(() => File.Delete(path));
            },
        });
        Assert.Equal(1, attempts);
        Assert.Equal("original", review.Text!.DisplayText);

        // Released afterwards.
        File.WriteAllText(path, "replaced");
        Assert.Equal("replaced", Review("a.ps1").Text!.DisplayText);
    }

    // Regression test for the race of "fingerprint, then read the file again to show it": another program replaces the file
    // all the time. With one capture per hash, the shown source always has the reported fingerprint.
    [Fact]
    public async Task TheShownSourceAlwaysMatchesTheFingerprintWhileTheFileIsBeingReplaced()
    {
        string path = _env.Write("a.py", new string('a', 1000) + "\n");
        string other = Path.Combine(_env.Base, "other.tmp");
        using var stop = new CancellationTokenSource();
        Task writer = Task.Run(
            () =>
            {
                for (int i = 0; !stop.IsCancellationRequested; i++)
                {
                    try
                    {
                        File.WriteAllText(other, new string((char)('a' + (i % 26)), 1000) + "\n");
                        File.Move(other, path, overwrite: true);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        // The review has it open.
                    }
                }
            },
            Token);

        PluginTrustService service = _env.Service();
        var seen = new HashSet<string>();
        int reviewed = 0;
        try
        {
            for (int i = 0; i < 2000 && (reviewed < 200 || seen.Count < 2); i++)
            {
                PluginSourceReview review = service.ReviewSource(_env.Root, Id("a.py"), Token);
                if (review.Status != PluginSourceReviewStatus.Reviewable)
                {
                    // Being replaced at this moment: unavailable, never a mixture.
                    Assert.Equal(PluginSourceReviewStatus.PluginUnavailable, review.Status);
                    continue;
                }

                reviewed++;
                seen.Add(review.Plugin!.Fingerprint.Value);
                Assert.Equal(review.Plugin.Fingerprint.Value, Sha256(Encoding.UTF8.GetBytes(review.Text!.DisplayText)));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await writer;
        }

        Assert.True(reviewed > 0 && seen.Count >= 2, $"The file was not replaced between reviews ({reviewed} reviews, {seen.Count} contents).");
    }

    [Fact]
    public void AnApprovalOfAReviewApprovesExactlyThoseBytes()
    {
        _env.Write("a.ps1", "reviewed");
        PluginTrustService service = _env.Service();
        PluginSourceReview review = service.ReviewSource(_env.Root, Id("a.ps1"), Token);
        PluginApprovalResult result = service.Approve(_env.Root, Id("a.ps1"), review.Plugin!.Fingerprint, Token);
        Assert.Equal(PluginApprovalStatus.Approved, result.Status);
        Assert.Equal(review.Plugin.Fingerprint, result.Approval!.Fingerprint);
        Assert.Equal(PluginTrustStatus.Approved, _env.Check(service, "a.ps1").Status);
    }

    [Fact]
    public void AFileThatChangedAfterItsReviewIsNotApproved()
    {
        string path = _env.Write("a.ps1", "reviewed");
        PluginTrustService service = _env.Service();
        PluginSourceReview review = service.ReviewSource(_env.Root, Id("a.ps1"), Token);

        // Same length and time stamps; only the bytes differ.
        DateTime written = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "REVIEWED");
        File.SetLastWriteTimeUtc(path, written);

        PluginApprovalResult result = service.Approve(_env.Root, Id("a.ps1"), review.Plugin!.Fingerprint, Token);
        Assert.Equal(PluginApprovalStatus.FingerprintMismatch, result.Status);
        Assert.Equal(PluginTrustStatus.PendingApproval, _env.Check(service, "a.ps1").Status);

        // Nothing was approved in its place; the replacement needs its own review.
        PluginSourceReview again = service.ReviewSource(_env.Root, Id("a.ps1"), Token);
        Assert.Equal("REVIEWED", again.Text!.DisplayText);
        Assert.NotEqual(review.Plugin.Fingerprint, again.Plugin!.Fingerprint);
    }

    [Fact]
    public void AFailedApprovalOfAReviewInvalidatesAnObsoleteApprovalAndApprovesNothing()
    {
        _env.Write("a.ps1", "first");
        PluginTrustService service = _env.Service();
        _env.Approve(service, "a.ps1");
        _env.Write("a.ps1", "second");
        PluginSourceReview review = service.ReviewSource(_env.Root, Id("a.ps1"), Token);

        // A review alone changes nothing in the store.
        Assert.Contains("\"pluginId\"", _env.StoreText(), StringComparison.Ordinal);
        _env.Write("a.ps1", "third");
        PluginApprovalResult result = service.Approve(_env.Root, Id("a.ps1"), review.Plugin!.Fingerprint, Token);
        Assert.Equal(PluginApprovalStatus.FingerprintMismatch, result.Status);
        Assert.True(result.ApprovalInvalidated);
        Assert.DoesNotContain("\"pluginId\"", _env.StoreText(), StringComparison.Ordinal);
    }

    [Fact]
    public void AReplacedFileIsNotApprovedUnderTheReviewedFingerprint()
    {
        string path = _env.Write("a.ps1", "reviewed");
        PluginTrustService service = _env.Service();
        PluginSourceReview review = service.ReviewSource(_env.Root, Id("a.ps1"), Token);
        File.Delete(path);
        Assert.Equal(PluginApprovalStatus.PluginUnavailable, service.Approve(_env.Root, Id("a.ps1"), review.Plugin!.Fingerprint, Token).Status);
        _env.Write("a.ps1", "another file");
        Assert.Equal(PluginApprovalStatus.FingerprintMismatch, service.Approve(_env.Root, Id("a.ps1"), review.Plugin.Fingerprint, Token).Status);
        Assert.Equal(PluginApprovalStatus.PluginUnavailable, service.Approve(_env.Root, Id("other.ps1"), review.Plugin.Fingerprint, Token).Status);
    }

    [Fact]
    public void ACancelledReviewReleasesTheFile()
    {
        string path = _env.WriteBytes("a.py", Lines(300_000));
        using var cancellation = new CancellationTokenSource();
        PluginTrustService service = _env.Service(hooks: new TrustTestHooks { ChunkHashed = _ => cancellation.Cancel() });
        Assert.Throws<OperationCanceledException>(() => service.ReviewSource(_env.Root, Id("a.py"), cancellation.Token));
        File.Delete(path);
        Assert.Throws<OperationCanceledException>(() => Review("a.py", token: new CancellationToken(canceled: true)));
    }

    [Fact]
    public void OrdinaryInspectionsAndTrustChecksCaptureNothing()
    {
        // The only inspection overload with a capture is the review's; the others pass none.
        Assert.Equal(1, typeof(PluginFileInspector).GetMethods().Count(method => method.GetParameters().Any(parameter => parameter.ParameterType == typeof(SourceCapture))));
        Assert.Equal(PluginDiscoveryOptions.Default.MaxEntries, PluginFileInspector.MaxEntries);
        byte[] bytes = Lines(PluginTrustService.MaxReviewBytes);
        _env.WriteBytes("a.py", bytes);
        PluginTrustService service = _env.Service();
        _ = service.Inspect(_env.Root, Id("a.py"), Token);
        long before = GC.GetAllocatedBytesForCurrentThread();
        _ = service.Inspect(_env.Root, Id("a.py"), Token);
        long inspected = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(inspected < PluginTrustService.MaxReviewBytes / 2, $"An inspection of {bytes.Length} bytes allocated {inspected} bytes.");
    }

    [Fact]
    public void TheExamplePluginsCanBeReviewedAsTheyAre()
    {
        string examples = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(examples, "plugins", "examples")))
        {
            examples = Path.GetDirectoryName(examples) ?? throw new DirectoryNotFoundException("plugins/examples");
        }

        foreach (string file in Directory.GetFiles(Path.Combine(examples, "plugins", "examples")).Where(file => !file.EndsWith(".md", StringComparison.OrdinalIgnoreCase)))
        {
            byte[] bytes = File.ReadAllBytes(file);
            _env.WriteBytes(Path.GetFileName(file), bytes);
            PluginSourceReview review = Review(Path.GetFileName(file));
            Assert.Equal(PluginSourceReviewStatus.Reviewable, review.Status);
            Assert.Equal(0, review.Text!.MarkedCharacters);
            Assert.Equal(Encoding.ASCII.GetString(bytes).Replace("\r\n", "\n", StringComparison.Ordinal), review.Text.DisplayText);
        }
    }

    // ASCII lines of 99 characters and a line break, cut at the given length.
    private static byte[] Lines(int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = i % 100 == 99 ? (byte)'\n' : (byte)('a' + (i % 26));
        }

        return bytes;
    }
}
