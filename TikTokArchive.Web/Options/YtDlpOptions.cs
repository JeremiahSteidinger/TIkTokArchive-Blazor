namespace TikTokArchive.Web.Options
{
    public class YtDlpOptions
    {
        public const string SectionName = "YtDlp";

        /// <summary>
        /// Path to a Netscape-format cookies.txt passed to yt-dlp via --cookies.
        /// Required for age-restricted/login-gated TikTok posts. The default points
        /// into the container's data directory, where POST /api/cookies (used by the
        /// Firefox companion extension) writes synced browser cookies. When the file
        /// doesn't exist, yt-dlp runs without cookies.
        /// </summary>
        public string CookiesFile { get; set; } = "/app/data/cookies.txt";

        /// <summary>
        /// Total tries (first run included) for a metadata fetch or download that fails with
        /// what looks like a transient error — network resets, 5xx responses, throttling.
        /// Failures that can't succeed on a retry (private/removed posts, login walls,
        /// unsupported URLs) and timeouts fail on the first try. 1 disables retries.
        /// </summary>
        public int MaxAttempts { get; set; } = 3;

        /// <summary>
        /// Wait before the first retry; each later retry waits three times longer
        /// (5s, 15s, 45s, …).
        /// </summary>
        public int RetryDelaySeconds { get; set; } = 5;
    }
}
