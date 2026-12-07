using System;
using System.Threading;
using System.Threading.Tasks;
using ActiveMQ.Artemis.Client.Exceptions;
using Amqp;
using Amqp.Framing;
using Microsoft.Extensions.Logging;

namespace ActiveMQ.Artemis.Client.Builders
{
    internal class RequestReplyClientBuilder
    {
        private readonly ILoggerFactory _loggerFactory;
        private readonly Session _session;

        public RequestReplyClientBuilder(ILoggerFactory loggerFactory, Session session)
        {
            _loggerFactory = loggerFactory;
            _session = session;
        }

        public async Task<RequestReplyClient> CreateAsync(RequestReplyClientConfiguration configuration, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var senderLink = await CreateSenderLink(configuration.Address).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var (receiverLink, replyToAddress) = await CreateReceiverLink().ConfigureAwait(false);
            configuration.ReplyToAddress = replyToAddress;
            return new RequestReplyClient(_loggerFactory, senderLink, receiverLink, configuration);
        }

        private async Task<SenderLink> CreateSenderLink(string address)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var senderLink = new SenderLink(_session, Guid.NewGuid().ToString(), new Target
            {
                Address = address
            }, OnAttached);
            senderLink.AddClosedCallback(OnClosed);
            await tcs.Task.ConfigureAwait(false);
            senderLink.Closed -= OnClosed;
            return senderLink;

            void OnAttached(ILink link, Attach attach)
            {
                if (attach != null)
                {
                    tcs.TrySetResult(true);
                }
            }

            void OnClosed(IAmqpObject sender, Error error)
            {
                // The error is null when closed cleanly, which still means it is never going to be established
                tcs.TrySetException(new CreateRpcClientException(error?.Description ?? "The link was closed before it was attached.", error?.Condition));
            }
        }

        private async Task<(ReceiverLink receiverLink, string address)> CreateReceiverLink()
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var receiverLink = new ReceiverLink(_session, Guid.NewGuid().ToString(), new Source
            {
                Dynamic = true
            }, OnAttached);
            receiverLink.AddClosedCallback(OnClosed);
            var address = await tcs.Task.ConfigureAwait(false);
            receiverLink.Closed -= OnClosed;
            return (receiverLink, address);

            void OnAttached(ILink link, Attach attach)
            {
                if (attach is { Source: Source source })
                {
                    tcs.TrySetResult(source.Address);
                }
            }

            void OnClosed(IAmqpObject sender, Error error)
            {
                // The error is null when closed cleanly, which still means it is never going to be established
                tcs.TrySetException(new CreateRpcClientException(error?.Description ?? "The link was closed before it was attached.", error?.Condition));
            }
        }
    }
}