using System;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Amqp.Framing;

namespace ActiveMQ.Artemis.Client.UnitTests.Utils
{
    /// <summary>
    /// A peer that holds back its answer to the begin of a session until told to send it, and watches what the client
    /// does with that session.
    /// </summary>
    public sealed class DelayedBeginPeer : RawPeer
    {
        private readonly TaskCompletionSource<bool> _answerBegin = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DelayedBeginPeer(Endpoint endpoint) : base(endpoint)
        {
        }

        public ManualResetEvent BeginReceived { get; } = new(false);

        public ManualResetEvent EndReceived { get; } = new(false);

        /// <summary>
        /// True when the client sent anything more while its begin was still unanswered.
        /// </summary>
        public bool ReceivedMoreBeforeAnswering { get; private set; }

        public void AnswerBegin() => _answerBegin.TrySetResult(true);

        protected override async Task HandleConnectionAsync(NetworkStream stream, CancellationToken cancellationToken)
        {
            byte[] frame;
            do
            {
                frame = await ReadFrame(stream, cancellationToken);
            } while (!IsPerformative(frame, BeginDescriptorCode));

            var channel = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(6));
            BeginReceived.Set();

            await _answerBegin.Task.WaitAsync(cancellationToken);
            ReceivedMoreBeforeAnswering = stream.DataAvailable;
            await WriteFrame(stream, new Begin
            {
                RemoteChannel = channel,
                IncomingWindow = 2048,
                OutgoingWindow = 2048,
                NextOutgoingId = 0,
                HandleMax = 63
            }, cancellationToken);

            while ((frame = await ReadFrame(stream, cancellationToken)) != null)
            {
                if (IsPerformative(frame, EndDescriptorCode))
                {
                    EndReceived.Set();
                }
                else if (IsPerformative(frame, CloseDescriptorCode))
                {
                    await WriteFrame(stream, new Close(), cancellationToken);
                    return;
                }
            }
        }
    }
}
