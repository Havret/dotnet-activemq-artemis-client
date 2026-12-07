using System;
using System.Threading;
using System.Threading.Tasks;
using ActiveMQ.Artemis.Client.Exceptions;
using ActiveMQ.Artemis.Client.UnitTests.Utils;
using Amqp.Framing;
using Amqp.Handler;
using Amqp.Listener;
using Xunit;
using Xunit.Abstractions;

namespace ActiveMQ.Artemis.Client.UnitTests
{
    public class AbandonedCreationSpec : ActiveMQNetSpec
    {
        public AbandonedCreationSpec(ITestOutputHelper output) : base(output)
        {
        }

        [Theory]
        [InlineData("producer")]
        [InlineData("anonymous producer")]
        [InlineData("consumer")]
        [InlineData("request-reply client")]
        public async Task Should_end_session_once_attach_frame_received_when_creation_cancelled_before_that(string kind)
        {
            var endpoint = GetUniqueEndpoint();
            var sessionEnded = new ManualResetEvent(false);
            var testHandler = new TestHandler(@event =>
            {
                if (@event.Id == EventId.SessionRemoteClose)
                {
                    sessionEnded.Set();
                }
            });
            using var host = CreateOpenedContainerHost(endpoint, testHandler);
            var linkProcessor = host.CreateTestLinkProcessor();
            var attachReceived = new TaskCompletionSource<AttachContext>(TaskCreationOptions.RunContinuationsAsynchronously);
            // hold back the Attach frame, until the test completes the attachment
            linkProcessor.SetHandler(context =>
            {
                attachReceived.TrySetResult(context);
                return true;
            });
            await using var connection = await CreateConnection(endpoint);
            var connectionClosed = false;
            connection.ConnectionClosed += (_, _) => connectionClosed = true;

            using var cts = new CancellationTokenSource();
            var createTask = Create(connection, kind, cts.Token);
            var attach = await attachReceived.Task.WaitAsync(Timeout);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => createTask);
            // Artemis can't cope with a session ended while it still owes an answer
            Assert.False(sessionEnded.WaitOne(ShortTimeout));

            attach.Complete(new TestLinkEndpoint(), attach.Attach.Role ? 0 : 30);
            Assert.True(sessionEnded.WaitOne(Timeout));

            linkProcessor.SetHandler(null);
            await using var producer = await connection.CreateAnonymousProducerAsync(CancellationToken);
            Assert.False(connectionClosed);
        }

        [Fact]
        public async Task Should_end_session_once_begin_frame_received_when_creation_cancelled_before_that()
        {
            var endpoint = GetUniqueEndpoint();
            using var peer = new DelayedBeginPeer(endpoint);
            await using var connection = await CreateConnection(endpoint);

            using var cts = new CancellationTokenSource();
            var createTask = connection.CreateAnonymousProducerAsync(cts.Token);
            Assert.True(peer.BeginReceived.WaitOne(Timeout));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => createTask);
            // give a premature end the time to arrive
            await Task.Delay(ShortTimeout);
            peer.AnswerBegin();

            Assert.True(peer.EndReceived.WaitOne(Timeout));
            // Artemis closes the connection when a session is ended before it answered the begin
            Assert.False(peer.ReceivedMoreBeforeAnswering);
        }

        [Fact]
        public async Task Should_not_grant_credit_to_consumer_when_its_creation_was_cancelled()
        {
            var endpoint = GetUniqueEndpoint();
            var sessionEnded = new ManualResetEvent(false);
            var testHandler = new TestHandler(@event =>
            {
                if (@event.Id == EventId.SessionRemoteClose)
                {
                    sessionEnded.Set();
                }
            });
            using var host = CreateOpenedContainerHost(endpoint, testHandler);
            var attachReceived = new TaskCompletionSource<AttachContext>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.CreateTestLinkProcessor().SetHandler(context =>
            {
                attachReceived.TrySetResult(context);
                return true;
            });
            await using var connection = await CreateConnection(endpoint);
            using var cts = new CancellationTokenSource();
            var createTask = connection.CreateConsumerAsync("a1", RoutingType.Anycast, cts.Token);
            var attach = await attachReceived.Task.WaitAsync(Timeout);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => createTask);

            var linkEndpoint = new CreditRecordingLinkEndpoint();
            attach.Complete(linkEndpoint, 0);

            Assert.True(sessionEnded.WaitOne(Timeout));
            Assert.False(linkEndpoint.CreditGranted);
        }

        [Fact]
        public async Task Should_end_session_when_broker_refuses_to_attach_link()
        {
            var endpoint = GetUniqueEndpoint();
            var sessionEnded = new ManualResetEvent(false);
            var testHandler = new TestHandler(@event =>
            {
                if (@event.Id == EventId.SessionRemoteClose)
                {
                    sessionEnded.Set();
                }
            });
            using var host = CreateOpenedContainerHost(endpoint, testHandler);
            host.CreateTestLinkProcessor().SetHandler(context =>
            {
                context.Complete(new Error(Amqp.ErrorCode.UnauthorizedAccess));
                return true;
            });
            await using var connection = await CreateConnection(endpoint);

            await Assert.ThrowsAsync<CreateProducerException>(() => connection.CreateAnonymousProducerAsync(CancellationToken));

            Assert.True(sessionEnded.WaitOne(Timeout));
        }

        private class CreditRecordingLinkEndpoint : LinkEndpoint
        {
            public bool CreditGranted { get; private set; }

            public override void OnMessage(MessageContext messageContext)
            {
            }

            public override void OnFlow(FlowContext flowContext) => CreditGranted |= flowContext.Messages > 0;

            public override void OnDisposition(DispositionContext dispositionContext)
            {
            }
        }

        private static async Task Create(IConnection connection, string kind, CancellationToken cancellationToken)
        {
            await using IAsyncDisposable resource = kind switch
            {
                "producer" => await connection.CreateProducerAsync("a1", RoutingType.Anycast, cancellationToken),
                "anonymous producer" => await connection.CreateAnonymousProducerAsync(cancellationToken),
                "consumer" => await connection.CreateConsumerAsync("a1", RoutingType.Anycast, cancellationToken),
                "request-reply client" => await connection.CreateRequestReplyClientAsync(cancellationToken),
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
            };
        }
    }
}
