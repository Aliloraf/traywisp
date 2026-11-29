using System.Collections.Immutable;
using System.Globalization;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Trust;

namespace TrayWisp.Runtime.Trust;

/// <summary>Outcome of <see cref="PluginTrustService.ReviewSource"/>.</summary>
public enum PluginSourceReviewStatus
{
    /// <summary>The complete source can be displayed, and the fingerprint is that of exactly those bytes.</summary>
    Reviewable,

    /// <summary>The file is larger than <see cref="PluginTrustService.MaxReviewBytes"/>. Its fingerprint is available, its source is not.</summary>
    TooLarge,

    /// <summary>The file was read and fingerprinted, but cannot be displayed faithfully (see <see cref="PluginSourceReview.Problem"/>).</summary>
    NotReviewable,

    /// <summary>The plugin could not be inspected right now (missing, locked, unreadable, too large, changing).</summary>
    PluginUnavailable,

    /// <summary>The root or plugin path is invalid, unsupported or unsafe.</summary>
    UnsafePath,
}

/// <summary>
/// One immutable source review: the fingerprint and the displayed source come from the same reads of the same validated
/// file handle. It authorizes nothing, is never persisted, and does not hold the file: it may have changed since.
/// </summary>
public sealed class PluginSourceReview
{
    internal PluginSourceReview(PluginSourceReviewStatus status, PluginTrustKey? key, PluginFingerprint? plugin, string? validatedFilePath, PluginSourceText? text, ImmutableArray<TrustDiagnostic> diagnostics)
    {
        Status = status;
        Key = key;
        Plugin = plugin;
        ValidatedFilePath = validatedFilePath;
        Encoding = text?.Encoding;
        Problem = text?.Problem ?? PluginSourceProblem.None;
        Text = status == PluginSourceReviewStatus.Reviewable ? text : null;
        Diagnostics = diagnostics;
    }

    /// <summary>The outcome. Only <see cref="PluginSourceReviewStatus.Reviewable"/> shows the source.</summary>
    public PluginSourceReviewStatus Status { get; }

    /// <summary>The validated root and identity, or <see langword="null"/> when they were invalid.</summary>
    public PluginTrustKey? Key { get; }

    /// <summary>The key, SHA-256 fingerprint and byte count of the original file bytes, when the file was read.</summary>
    public PluginFingerprint? Plugin { get; }

    /// <summary>The exact file that was read, with its on-disk spelling, when it was read. For display only; never launched.</summary>
    public string? ValidatedFilePath { get; }

    /// <summary>The detected encoding, when one was detected.</summary>
    public PluginSourceEncoding? Encoding { get; }

    /// <summary>Why the source cannot be displayed, with <see cref="PluginSourceReviewStatus.NotReviewable"/>.</summary>
    public PluginSourceProblem Problem { get; }

    /// <summary>The complete displayed source, only when <see cref="PluginSourceReviewStatus.Reviewable"/>.</summary>
    public PluginSourceText? Text { get; }

    /// <summary>Why the source is not available. Empty when <see cref="PluginSourceReviewStatus.Reviewable"/>.</summary>
    public ImmutableArray<TrustDiagnostic> Diagnostics { get; }
}

public sealed partial class PluginTrustService
{
    /// <summary>Largest plugin file whose source is shown for review: 1 MiB of bytes actually read.</summary>
    public const int MaxReviewBytes = 1024 * 1024;

    /// <summary>
    /// Inspects a plugin exactly as <see cref="Inspect"/> does (same path validation, handle sharing, post-read checks, limits
    /// and cancellation) and additionally returns its source for review, captured by the hashing loop itself: the displayed
    /// source and the fingerprint are two views of the same bytes. Approves, executes and stores nothing.
    /// </summary>
    /// <remarks>
    /// At most <see cref="MaxReviewBytes"/> are kept, counted on the bytes read. A larger file is still fingerprinted (up to
    /// <see cref="MaxPluginFileBytes"/>), but none of it is shown: it is never shown in part.
    /// </remarks>
    /// <param name="rootPath">The plugin root, a fully qualified local path.</param>
    /// <param name="pluginId">The plugin's identity.</param>
    /// <param name="cancellationToken">Cancels the review.</param>
    /// <exception cref="OperationCanceledException">The review was cancelled.</exception>
    public PluginSourceReview ReviewSource(string rootPath, PluginId pluginId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rootPath);
        ArgumentNullException.ThrowIfNull(pluginId);
        cancellationToken.ThrowIfCancellationRequested();

        TrustFailure? failure = TryCreateKey(rootPath, pluginId, out PluginTrustKey? key);
        var capture = new SourceCapture(MaxReviewBytes);
        PluginFingerprint? plugin = null;
        string? filePath = null;
        if (failure is null && OperatingSystem.IsWindows())
        {
            failure = new PluginFileInspector(_hooks).Inspect(key!, capture, cancellationToken, out InspectedPlugin? inspected);
            using (inspected)
            {
                plugin = inspected?.Plugin;
                filePath = inspected?.FilePath;
            }
        }

        if (failure is not null)
        {
            PluginSourceReviewStatus status = failure.Kind == TrustFailureKind.PluginUnavailable ? PluginSourceReviewStatus.PluginUnavailable : PluginSourceReviewStatus.UnsafePath;
            return new PluginSourceReview(status, key, plugin: null, validatedFilePath: null, text: null, [failure.Diagnostic]);
        }

        string what = Describe(key!);
        if (capture.Overflowed)
        {
            return new PluginSourceReview(
                PluginSourceReviewStatus.TooLarge,
                key,
                plugin,
                filePath,
                text: null,
                [new TrustDiagnostic(
                    PluginDiagnosticSeverity.Warning,
                    TrustDiagnosticCode.SourceTooLargeToReview,
                    string.Create(CultureInfo.InvariantCulture, $"{what} has {plugin!.ContentLength} bytes, more than the review limit of {MaxReviewBytes}. It is not shown, not even in part."))]);
        }

        PluginSourceText text = PluginSourceText.Create(capture.Bytes, PluginFileNameParser.Parse(key!.Id.FileName).FileName!.Language);
        if (text.IsDisplayable)
        {
            return new PluginSourceReview(PluginSourceReviewStatus.Reviewable, key, plugin, filePath, text, []);
        }

        TrustDiagnosticCode code = text.Problem is PluginSourceProblem.AmbiguousEncoding or PluginSourceProblem.UnsupportedEncoding
            ? TrustDiagnosticCode.SourceEncodingNotReviewable
            : TrustDiagnosticCode.SourceNotReviewable;
        return new PluginSourceReview(
            PluginSourceReviewStatus.NotReviewable,
            key,
            plugin,
            filePath,
            text,
            [new TrustDiagnostic(PluginDiagnosticSeverity.Warning, code, $"{what} cannot be shown for review. {text.Explanation}")]);
    }
}
