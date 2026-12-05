using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TikTokArchive.Entities;
using TikTokArchive.Web.Options;

namespace TikTokArchive.Web.Services
{
    /// <summary>
    /// Fingerprints video files for the duplicate finder. The Videos table is the queue: every
    /// row with a null HashedAt (new ingests, re-downloads, an admin re-scan, and — on first
    /// start after upgrading — the whole existing archive) gets a SHA-256 and a perceptual hash.
    /// Hashing is local and deterministic, so there's no retry/backoff: a failure is recorded in
    /// HashErrorMessage and the row is left alone until someone re-queues it.
    /// </summary>
    public class DuplicateHashBackgroundService : BackgroundService
    {
        public const string MonitorKey = "duplicate-hash";

        // The file's extension isn't stored, so probe — same list as the other media workers.
        private static readonly string[] VideoExtensions =
            [".mp4", ".mov", ".avi", ".mkv", ".webm", ".m4v", ".flv"];

        private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

        private readonly DuplicateHashSignal _signal;
        private readonly IServiceProvider _serviceProvider;
        private readonly BackgroundTaskMonitor _monitor;
        private readonly VideoFingerprinter _fingerprinter;
        private readonly MediaStorageOptions _mediaOptions;
        private readonly DuplicateDetectionOptions _options;
        private readonly ILogger<DuplicateHashBackgroundService> _logger;

        public DuplicateHashBackgroundService(
            DuplicateHashSignal signal,
            IServiceProvider serviceProvider,
            BackgroundTaskMonitor monitor,
            VideoFingerprinter fingerprinter,
            IOptions<MediaStorageOptions> mediaOptions,
            IOptions<DuplicateDetectionOptions> options,
            ILogger<DuplicateHashBackgroundService> logger)
        {
            _signal = signal;
            _serviceProvider = serviceProvider;
            _monitor = monitor;
            _fingerprinter = fingerprinter;
            _mediaOptions = mediaOptions.Value;
            _options = options.Value;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("Duplicate Hash Background Service started");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var processedAny = await ProcessBatchAsync(stoppingToken);
                    if (!processedAny)
                    {
                        await _signal.WaitAsync(PollInterval, stoppingToken);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in duplicate hash worker loop");
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
            }

            _logger.LogInformation("Duplicate Hash Background Service stopped");
        }

        private async Task<bool> ProcessBatchAsync(CancellationToken cancellationToken)
        {
            List<(int Id, string VideoId, string Description)> due;
            using (var scope = _serviceProvider.CreateScope())
            {
                var dbContext = scope.ServiceProvider.GetRequiredService<TikTokArchiveDbContext>();
                due = (await dbContext.Videos
                        .AsNoTracking()
                        .Where(v => v.HashedAt == null)
                        .OrderBy(v => v.Id)
                        .Select(v => new { v.Id, v.TikTokVideoId, v.Description })
                        .Take(Math.Max(1, _options.BatchSize))
                        .ToListAsync(cancellationToken))
                    .Select(v => (v.Id, v.TikTokVideoId, v.Description))
                    .ToList();
            }

            foreach (var (id, videoId, description) in due)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ProcessVideoAsync(id, videoId, description, cancellationToken);
            }

            return due.Count > 0;
        }

        private async Task ProcessVideoAsync(int id, string videoId, string description, CancellationToken cancellationToken)
        {
            var filePath = ResolveVideoFile(videoId);
            _monitor.BeginItem(MonitorKey,
                filePath != null ? Path.GetFileName(filePath) : videoId,
                BackgroundTaskMonitor.Snippet(description), "Fingerprinting");

            string? error = null;
            try
            {
                VideoFingerprint? fingerprint = null;
                if (filePath == null)
                {
                    error = "Video file not found";
                }
                else
                {
                    fingerprint = await _fingerprinter.ComputeAsync(filePath, cancellationToken);
                    error = fingerprint.Warning;
                }

                var contentHash = fingerprint?.ContentHash;
                var perceptualHash = fingerprint?.PerceptualHash;
                var duration = fingerprint?.DurationSeconds;

                using var scope = _serviceProvider.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<TikTokArchiveDbContext>();

                // Set-based and keyed by Id: a video deleted mid-hash just updates 0 rows. The
                // HashedAt == null guard skips the write if the row was already re-hashed.
                await dbContext.Videos
                    .Where(v => v.Id == id && v.HashedAt == null)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(v => v.ContentHash, contentHash)
                        .SetProperty(v => v.PerceptualHash, perceptualHash)
                        .SetProperty(v => v.DurationSeconds, duration)
                        .SetProperty(v => v.HashErrorMessage, error)
                        .SetProperty(v => v.HashedAt, DateTime.UtcNow), cancellationToken);

                if (error != null)
                {
                    _logger.LogWarning("Fingerprinting video {VideoId}: {Error}", videoId, error);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Reading the file itself failed (I/O error, permissions). Record it so the
                // worker doesn't spin on the same row; a re-scan from the duplicates page retries.
                error = ex.GetFullMessage();
                _logger.LogError(ex, "Error fingerprinting video {VideoId}", videoId);

                using var scope = _serviceProvider.CreateScope();
                var dbContext = scope.ServiceProvider.GetRequiredService<TikTokArchiveDbContext>();
                await dbContext.Videos
                    .Where(v => v.Id == id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(v => v.HashErrorMessage, error)
                        .SetProperty(v => v.HashedAt, DateTime.UtcNow), cancellationToken);
            }
            finally
            {
                _monitor.CompleteItem(MonitorKey, error);
            }
        }

        private string? ResolveVideoFile(string videoId)
        {
            foreach (var ext in VideoExtensions)
            {
                var path = Path.Combine(_mediaOptions.VideosPath, $"{videoId}{ext}");
                if (File.Exists(path)) return path;
            }

            return null;
        }
    }
}
