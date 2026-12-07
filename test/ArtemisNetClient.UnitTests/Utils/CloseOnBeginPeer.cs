using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Amqp.Framing;

namespace ActiveMQ.Artemis.Client.UnitTests.Utils
{
    /// <summary>
    /// A peer that closes the connection without an error as soon as the client tries to begin a session, without ever
    /// answering the begin.
    /// </summary>
    public sealed class CloseOnBeginPeer : RawPeer
    {
        public CloseOnBeginPeer(Endpoint endpoint) : base(endpoint)
        {
        }

        /// <summary>
        /// Set when the close frame has been sent in response to the begin.
        /// </summary>
        public ManualResetEvent CloseSent { get; } = new(false);

        protected override async Task HandleConnectionAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            while (!IsPerformative(await ReadFrame(stream, cancellationToken), BeginDescriptorCode))
            {
            }

            // A clean close, the error is deliberately left out
            await WriteFrame(stream, new Close(), cancellationToken);
            CloseSent.Set();

            // Wait for the client to answer the close and hang up
            while (await ReadFrame(stream, cancellationToken) != null)
            {
            }
        }
    }
}
