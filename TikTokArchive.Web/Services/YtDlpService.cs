using System.Diagnostics;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using TikTokArchive.Entities;
using TikTokArchive.Web.Options;

namespace TikTokArchive.Web.Services
{
    public interface IYtDlpService
    {
        Task<TikTokVideo> FetchMetadataAsync(string videoUrl, CancellationToken cancellationToken = default);
        Task DownloadVideoAsync(string videoUrl, string outputTemplate, CancellationToken cancellationToken = default);
    }

    public class YtDlpService : IYtDlpService
    {
        private static readonly string ToolPath = Path.Combine(AppContext.BaseDirectory, "Tools", "yt-dlp");

        // A hung yt-dlp would otherwise block the single-worker ingest queue forever.
        private static readonly TimeSpan MetadataTimeout = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);

        // yt-dlp's own retries cover a single dropped connection or fragment mid-transfer;
        // the attempt loop below covers runs that fail outright (e.g. a flaky extractor
        // API response). Socket timeout keeps a stalled connection from eating the whole
        // process timeout.
        private static readonly string[] NetworkRetryArguments =
        {
            "--retries", "5",
            "--fragment-retries", "5",
            "--extractor-retries", "3",
            "--retry-sleep", "exp=1:20",
            "--socket-timeout", "30"
        };

        // stderr fragments meaning a retry can't help: the post is gone, private, gated
        // behind a login, or the URL isn't something yt-dlp can handle. Kept specific so a
        // transient "503: Service Unavailable" still counts as retryable.
        private static readonly string[] PermanentErrorMarkers =
        {
            "private", "video unavailable", "video is unavailable", "post unavailable",
            "removed", "deleted", "does not exist", "is not available", "isn't available",
            "unsupported url", "login", "logged-in", "log in", "cookies", "rate-limit",
            "http error 401", "http error 403", "http error 404", "http error 410",
            "no video formats", "requested format is not available"
        };

        private readonly ILogger<YtDlpService> _logger;
        private readonly string? _cookiesFile;
        private readonly int _maxAttempts;
        private readonly TimeSpan _retryDelay;

        public YtDlpService(IOptions<YtDlpOptions> options, ILogger<YtDlpService> logger)
        {
            _logger = logger;
            _cookiesFile = options.Value.CookiesFile;
            _maxAttempts = Math.Max(1, options.Value.MaxAttempts);
            _retryDelay = TimeSpan.FromSeconds(Math.Max(0, options.Value.RetryDelaySeconds));
        }

        public Task<TikTokVideo> FetchMetadataAsync(string videoUrl, CancellationToken cancellationToken = default) =>
            WithRetriesAsync("metadata fetch", videoUrl, () => FetchMetadataOnceAsync(videoUrl, cancellationToken), cancellationToken);

        public Task DownloadVideoAsync(string videoUrl, string outputTemplate, CancellationToken cancellationToken = default) =>
            WithRetriesAsync("download", videoUrl, async () =>
            {
                await DownloadVideoOnceAsync(videoUrl, outputTemplate, cancellationToken);
                return true;
            }, cancellationToken);

        /// <summary>
        /// Runs a yt-dlp operation, retrying transient failures with exponential backoff.
        /// Downloads resume from yt-dlp's .part file, so a retry doesn't start from zero.
        /// </summary>
        private async Task<T> WithRetriesAsync<T>(
            string operation, string videoUrl, Func<Task<T>> action, CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await action();
                }
                catch (YtDlpException ex) when (ex.IsTransient && attempt < _maxAttempts)
                {
                    var delay = _retryDelay * Math.Pow(3, attempt - 1);
                    _logger.LogWarning(
                        "yt-dlp {Operation} for {Url} failed (attempt {Attempt} of {MaxAttempts}); retrying in {Delay}s: {Error}",
                        operation, videoUrl, attempt, _maxAttempts, delay.TotalSeconds, ex.Message);
                    await Task.Delay(delay, cancellationToken);
                }
                catch (YtDlpException ex) when (ex.IsTransient && attempt > 1)
                {
                    throw new YtDlpException($"{ex.Message} (gave up after {attempt} attempts)", isTransient: true);
                }
            }
        }

        private async Task<TikTokVideo> FetchMetadataOnceAsync(string videoUrl, CancellationToken cancellationToken)
        {
            var arguments = BuildArguments(
                new[] { "--dump-json", "--skip-download", "--no-warnings", "--no-playlist" }, videoUrl);
            var (exitCode, stdout, stderr) = await RunAsync(arguments, MetadataTimeout, cancellationToken);

            if (exitCode != 0)
            {
                throw Failure("yt-dlp metadata fetch failed", stderr);
            }

            var metadata = JsonConvert.DeserializeObject<TikTokVideo>(stdout);
            if (metadata == null || string.IsNullOrEmpty(metadata.VideoId))
            {
                throw new InvalidOperationException("Failed to extract video ID from yt-dlp metadata");
            }

            return metadata;
        }

        private async Task DownloadVideoOnceAsync(string videoUrl, string outputTemplate, CancellationToken cancellationToken)
        {
            // Prefer H.264 over TikTok's HEVC (bytevc1) formats. yt-dlp's default picks the
            // highest resolution, which is often an HEVC stream — and TikTok delivers those
            // video-only (no audio track) even though yt-dlp reports them as having aac audio.
            // Preferring H.264 yields a progressive stream that actually carries audio and,
            // as a bonus, plays in every browser (HEVC frequently won't in a <video> tag).
            // -S only reorders preference, so it still falls back gracefully if no H.264 exists.
            var arguments = BuildArguments(
                new[] { "--no-warnings", "--no-playlist", "-S", "vcodec:h264", "-o", outputTemplate }, videoUrl);
            var (exitCode, _, stderr) = await RunAsync(arguments, DownloadTimeout, cancellationToken);

            if (exitCode != 0)
            {
                throw Failure("yt-dlp download failed", stderr);
            }
        }

        private static YtDlpException Failure(string prefix, string stderr) =>
            new($"{prefix}: {Summarize(stderr)}", IsTransientFailure(stderr));

        private static bool IsTransientFailure(string stderr) =>
            !PermanentErrorMarkers.Any(marker => stderr.Contains(marker, StringComparison.OrdinalIgnoreCase));

        private List<string> BuildArguments(IEnumerable<string> baseArguments, string videoUrl)
        {
            var arguments = new List<string>(baseArguments);
            arguments.AddRange(NetworkRetryArguments);

            if (!string.IsNullOrEmpty(_cookiesFile))
            {
                if (File.Exists(_cookiesFile))
                {
                    arguments.Add("--cookies");
                    arguments.Add(_cookiesFile);
                }
                else
                {
                    // Absent by default until cookies are synced — not an error.
                    _logger.LogDebug("Cookies file {CookiesFile} does not exist; running yt-dlp without cookies", _cookiesFile);
                }
            }

            arguments.Add(videoUrl);
            return arguments;
        }

        private async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(
            IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo(ToolPath)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            _logger.LogDebug("Running yt-dlp {Arguments}", string.Join(' ', arguments));

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start yt-dlp process");

            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutSource.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }

                if (cancellationToken.IsCancellationRequested) throw;

                // TimeoutException (not a cancellation) so the job fails with a clear
                // message instead of being mistaken for an application shutdown.
                throw new TimeoutException($"yt-dlp did not finish within {timeout.TotalMinutes:0} minutes");
            }

            return (process.ExitCode, await stdoutTask, await stderrTask);
        }

        private static string Summarize(string stderr)
        {
            var trimmed = stderr.Trim();
            var summary = trimmed.Length <= 500 ? trimmed : trimmed[..500];

            // Instagram gates most content behind login; turn its most common failures into an
            // actionable message. Matches the observed wordings: "login required", "rate-limit
            // reached", and "…accessible in your browser without being logged-in… use --cookies".
            if (summary.Contains("login", StringComparison.OrdinalIgnoreCase) ||
                summary.Contains("logged-in", StringComparison.OrdinalIgnoreCase) ||
                summary.Contains("rate-limit", StringComparison.OrdinalIgnoreCase) ||
                summary.Contains("cookies", StringComparison.OrdinalIgnoreCase))
            {
                summary += " — sync cookies from the browser extension and retry.";
            }

            return summary;
        }

        /// <summary>
        /// A yt-dlp run that exited non-zero. Still an <see cref="InvalidOperationException"/>
        /// so callers that handled the old failures keep working.
        /// </summary>
        private sealed class YtDlpException : InvalidOperationException
        {
            public YtDlpException(string message, bool isTransient) : base(message)
            {
                IsTransient = isTransient;
            }

            public bool IsTransient { get; }
        }
    }
}
