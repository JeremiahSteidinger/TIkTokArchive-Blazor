using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using TikTokArchive.Web.Options;

namespace TikTokArchive.Web.Services
{
    /// <summary>The fingerprints of one video file. Perceptual fields are null if ffmpeg couldn't produce them.</summary>
    public record VideoFingerprint(string ContentHash, string? PerceptualHash, double? DurationSeconds, string? Warning);

    /// <summary>
    /// Computes the two fingerprints the duplicate finder compares:
    /// <list type="bullet">
    /// <item>a SHA-256 of the file bytes, for exact copies, and</item>
    /// <item>a perceptual hash: <see cref="FrameCount"/> frames sampled at fixed fractions of the
    /// duration, each shrunk to 17×16 grayscale and reduced to a 256-bit difference hash (dHash,
    /// one bit per "is this pixel darker than its right neighbour"). Re-encoding, a different
    /// bitrate or resolution barely moves those bits, so a repost of the same clip under a new id
    /// still lands within a few percent of the original, while different videos differ in ~half.
    /// 16×16 rather than the classic 8×8 so that two different videos shot in the same room with
    /// the same framing still come apart.</item>
    /// </list>
    /// </summary>
    public class VideoFingerprinter
    {
        // Changing any of these invalidates every stored PerceptualHash (Decode then rejects the
        // old ones, so they simply stop matching until a re-scan).
        /// <summary>Frames sampled per video.</summary>
        public const int FrameCount = 8;
        private const int HashWidth = 17;  // 17 columns → 16 horizontal differences per row
        private const int HashHeight = 16; // 16 rows → 256 bits
        private const int BitsPerFrame = (HashWidth - 1) * HashHeight;
        private const int WordsPerFrame = BitsPerFrame / 64;
        private const int FrameBytes = HashWidth * HashHeight;

        /// <summary>Total bits in one video's perceptual hash.</summary>
        public const int TotalBits = FrameCount * BitsPerFrame;

        // A frame whose pixel standard deviation (0–255 scale) is below this is effectively a
        // solid colour (black intro, fade) and its dHash is compression noise.
        private const double FlatFrameStdDev = 8;

        private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

        private readonly DuplicateDetectionOptions _options;

        public VideoFingerprinter(IOptions<DuplicateDetectionOptions> options)
        {
            _options = options.Value;
        }

        public async Task<VideoFingerprint> ComputeAsync(string filePath, CancellationToken ct)
        {
            var contentHash = await ComputeSha256Async(filePath, ct);

            try
            {
                var duration = await ProbeDurationAsync(filePath, ct);
                if (duration is not > 0)
                {
                    return new VideoFingerprint(contentHash, null, null, "Could not read the video's duration");
                }

                // Reposts often add black bars (letterboxing, or a vertical video padded into a
                // square frame). Hashing only the picture area keeps those matching the original.
                var crop = await DetectCropAsync(filePath, duration.Value, ct);

                var hash = new ulong[FrameCount * WordsPerFrame];
                var detailedFrames = 0;
                for (var i = 0; i < FrameCount; i++)
                {
                    // Centres of FrameCount equal slices, e.g. 10%, 30%, 50%, 70%, 90% — keeps
                    // away from the very first/last frames, where fades and end cards live.
                    var at = duration.Value * (i + 0.5) / FrameCount;
                    var pixels = await ExtractFrameAsync(filePath, at, crop, ct);
                    DifferenceHash(pixels, hash.AsSpan(i * WordsPerFrame, WordsPerFrame));
                    if (StdDev(pixels) >= FlatFrameStdDev) detailedFrames++;
                }

                // A video that's mostly solid frames would "match" every other mostly-solid video.
                if (detailedFrames < FrameCount / 2)
                {
                    return new VideoFingerprint(contentHash, null, duration,
                        "Too few detailed frames for a visual fingerprint; exact matching only");
                }

                return new VideoFingerprint(contentHash, Encode(hash), duration, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The SHA-256 is still useful on its own, so keep it and record why the
                // visual fingerprint is missing.
                return new VideoFingerprint(contentHash, null, null, $"Visual fingerprint failed: {ex.Message}");
            }
        }

        public static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
        {
            await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1 << 20, useAsync: true);
            var hash = await SHA256.HashDataAsync(stream, ct);
            return Convert.ToHexStringLower(hash);
        }

        /// <summary>
        /// Parses a stored PerceptualHash back into bits; null if malformed or produced with
        /// different hash dimensions.
        /// </summary>
        public static ulong[]? Decode(string? perceptualHash)
        {
            var words = FrameCount * WordsPerFrame;
            if (string.IsNullOrEmpty(perceptualHash) || perceptualHash.Length != words * 16) return null;

            var hash = new ulong[words];
            for (var i = 0; i < words; i++)
            {
                if (!ulong.TryParse(perceptualHash.AsSpan(i * 16, 16), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out hash[i]))
                {
                    return null;
                }
            }
            return hash;
        }

        /// <summary>
        /// Fraction of bits that agree, 0–1. Identical footage scores ~1, unrelated videos ~0.5
        /// (half the bits agree by chance).
        /// </summary>
        public static double Similarity(ulong[] a, ulong[] b)
        {
            var differing = 0;
            for (var i = 0; i < a.Length; i++)
            {
                differing += BitOperations.PopCount(a[i] ^ b[i]);
            }
            return 1 - (double)differing / TotalBits;
        }

        private static string Encode(ulong[] hash) =>
            string.Concat(hash.Select(w => w.ToString("x16", CultureInfo.InvariantCulture)));

        private static void DifferenceHash(byte[] pixels, Span<ulong> destination)
        {
            var bit = 0;
            for (var row = 0; row < HashHeight; row++)
            {
                for (var col = 0; col < HashWidth - 1; col++)
                {
                    var left = pixels[row * HashWidth + col];
                    var right = pixels[row * HashWidth + col + 1];
                    if (left < right) destination[bit / 64] |= 1UL << (bit % 64);
                    bit++;
                }
            }
        }

        private static double StdDev(byte[] pixels)
        {
            var mean = pixels.Average(p => (double)p);
            return Math.Sqrt(pixels.Average(p => (p - mean) * (p - mean)));
        }

        private async Task<double?> ProbeDurationAsync(string filePath, CancellationToken ct)
        {
            var (exit, stdout, stderr) = await RunAsync(_options.FfprobePath,
                ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", filePath], ct);
            if (exit != 0)
            {
                throw new InvalidOperationException($"ffprobe failed: {Trim(stderr)}");
            }

            var text = System.Text.Encoding.UTF8.GetString(stdout).Trim();
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                ? seconds
                : null;
        }

        private static readonly Regex CropPattern = new(@"crop=(\d+):(\d+):(\d+):(\d+)", RegexOptions.Compiled);

        /// <summary>
        /// Finds the picture area inside any black borders by running ffmpeg's cropdetect over a
        /// couple of seconds from the middle of the video. Returns an ffmpeg crop filter, or null
        /// when there's nothing to trim or the result looks wrong (e.g. a dark scene).
        /// </summary>
        private async Task<string?> DetectCropAsync(string filePath, double duration, CancellationToken ct)
        {
            var start = Math.Max(0, duration / 2 - 1);
            // reset=0 accumulates over the whole window, so the final line is the union of every
            // frame's picture area — a briefly dark frame can't shrink it.
            var (exit, _, stderr) = await RunAsync(_options.FfmpegPath,
                ["-nostdin", "-v", "info",
                 "-ss", start.ToString("0.###", CultureInfo.InvariantCulture),
                 "-i", filePath, "-t", "2",
                 "-vf", "cropdetect=limit=24:round=2:reset=0",
                 "-an", "-f", "null", "-"], ct);
            if (exit != 0) return null;

            var matches = CropPattern.Matches(stderr);
            if (matches.Count == 0) return null;

            var m = matches[^1];
            int w = int.Parse(m.Groups[1].Value), h = int.Parse(m.Groups[2].Value);
            int x = int.Parse(m.Groups[3].Value), y = int.Parse(m.Groups[4].Value);
            if (x == 0 && y == 0) return null; // no border found

            // A crop that removes most of the frame is a dark scene, not a border.
            var fullWidth = w + 2 * x;
            var fullHeight = h + 2 * y;
            if (w < fullWidth / 3 || h < fullHeight / 3) return null;

            return $"crop={w}:{h}:{x}:{y}";
        }

        private async Task<byte[]> ExtractFrameAsync(string filePath, double atSeconds, string? crop, CancellationToken ct)
        {
            // -ss before -i seeks by keyframe then decodes forward to the exact time — fast even
            // on long files. area scaling averages each block rather than picking a pixel, which
            // is what keeps the hash stable across resolutions and compression noise.
            var (exit, stdout, stderr) = await RunAsync(_options.FfmpegPath,
                ["-nostdin", "-v", "error",
                 "-ss", atSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                 "-i", filePath,
                 "-frames:v", "1",
                 "-vf", (crop != null ? crop + "," : "") + $"scale={HashWidth}:{HashHeight}:flags=area,format=gray",
                 "-f", "rawvideo", "-"], ct);
            if (exit != 0)
            {
                throw new InvalidOperationException($"ffmpeg failed: {Trim(stderr)}");
            }
            if (stdout.Length < FrameBytes)
            {
                throw new InvalidOperationException($"ffmpeg returned no frame at {atSeconds:0.##}s");
            }

            return stdout[..FrameBytes];
        }

        private static async Task<(int ExitCode, byte[] Stdout, string Stderr)> RunAsync(
            string tool, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo(tool)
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

            Process process;
            try
            {
                process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException($"Failed to start {tool}");
            }
            catch (Win32Exception ex)
            {
                throw new InvalidOperationException($"{tool} is not installed or not on PATH", ex);
            }

            using (process)
            {
                using var stdout = new MemoryStream();
                var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(stdout, cancellationToken);
                var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(Timeout);
                try
                {
                    await process.WaitForExitAsync(timeoutSource.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }

                    if (cancellationToken.IsCancellationRequested) throw;

                    throw new TimeoutException($"{tool} did not finish within {Timeout.TotalMinutes:0} minutes");
                }

                await stdoutTask;
                return (process.ExitCode, stdout.ToArray(), await stderrTask);
            }
        }

        private static string Trim(string stderr)
        {
            var trimmed = stderr.Trim();
            return trimmed.Length <= 300 ? trimmed : trimmed[..300];
        }
    }
}
