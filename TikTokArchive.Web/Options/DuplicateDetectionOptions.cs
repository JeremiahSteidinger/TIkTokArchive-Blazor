namespace TikTokArchive.Web.Options
{
    public class DuplicateDetectionOptions
    {
        public const string SectionName = "DuplicateDetection";

        /// <summary>Master switch for the hashing worker. The duplicates page works either way.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>ffmpeg executable, used to sample frames for the perceptual fingerprint.</summary>
        public string FfmpegPath { get; set; } = "ffmpeg";

        /// <summary>ffprobe executable, used to read the video's duration.</summary>
        public string FfprobePath { get; set; } = "ffprobe";

        /// <summary>How many videos a single poll cycle hashes before looping back.</summary>
        public int BatchSize { get; set; } = 20;

        /// <summary>
        /// Two videos count as visually the same when at least this fraction of their perceptual
        /// hash bits agree. Re-encodes of the same clip score ~0.95–1.0; unrelated videos ~0.5.
        /// Raise it if you see false matches, lower it to catch reposts with heavier edits
        /// (watermarks, overlays).
        /// </summary>
        public double MinVisualSimilarity { get; set; } = 0.88;

        /// <summary>
        /// Durations must agree within this many seconds, or this fraction of the longer video,
        /// whichever is larger, before frames are compared.
        /// </summary>
        public double DurationToleranceSeconds { get; set; } = 1.0;
        public double DurationToleranceFraction { get; set; } = 0.03;
    }
}
