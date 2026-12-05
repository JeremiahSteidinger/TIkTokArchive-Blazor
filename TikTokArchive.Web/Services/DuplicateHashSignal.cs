using System.Threading.Channels;

namespace TikTokArchive.Web.Services
{
    /// <summary>
    /// Wake-up signal for the duplicate hashing worker. Carries no payload — videos with a null
    /// HashedAt are the queue; this only lets the worker react promptly instead of waiting out
    /// its poll interval. Mirrors <see cref="TranscriptionSignal"/>.
    /// </summary>
    public class DuplicateHashSignal
    {
        private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

        public void Notify() => _channel.Writer.TryWrite(true);

        /// <summary>Waits until notified or the timeout elapses, whichever comes first.</summary>
        public async Task WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                await _channel.Reader.ReadAsync(timeoutSource.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Timeout elapsed — fall through to the next poll.
            }
        }
    }
}
