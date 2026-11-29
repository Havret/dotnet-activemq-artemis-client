using System;
using System.Threading;
using System.Threading.Tasks;
using ActiveMQ.Artemis.Client.Builders;
using ActiveMQ.Artemis.Client.Exceptions;
using ActiveMQ.Artemis.Client.InternalUtilities;
using ActiveMQ.Artemis.Client.MessageIdPolicy;
using ActiveMQ.Artemis.Client.Transactions;
using Amqp;
using Amqp.Framing;
using Microsoft.Extensions.Logging;

namespace ActiveMQ.Artemis.Client
{
    internal class Connection : IConnection
    {
        private readonly Amqp.Connection _connection;
        private readonly Func<IMessageIdPolicy> _messageIdPolicyFactory;
        private readonly ILoggerFactory _loggerFactory;
        private readonly TransactionsManager _transactionsManager;
        private bool _closed;
        private bool _disposed;
        private Error _error;

        public Connection(ILoggerFactory loggerFactory, Endpoint endpoint, Amqp.Connection connection, Func<IMessageIdPolicy> messageIdPolicyFactory)
        {
            _loggerFactory = loggerFactory;
            Endpoint = endpoint;
            _connection = connection;
            _messageIdPolicyFactory = messageIdPolicyFactory;
            _connection.AddClosedCallback(OnConnectionClosed);
            _transactionsManager = new TransactionsManager(this);
        }

        public Endpoint Endpoint { get; }
        public bool IsOpened => _connection.ConnectionState == ConnectionState.Opened;

        public async Task<ITopologyManager> CreateTopologyManagerAsync(CancellationToken cancellationToken = default)
        {
            CheckState();
            
            try
            {
                var configuration = new RequestReplyClientConfiguration
                {
                    Address = "activemq.management"
                };
                var requestReplyClient = await CreateOnNewSession(
                    session => new RequestReplyClientBuilder(_loggerFactory, session).CreateAsync(configuration, cancellationToken),
                    cancellationToken).ConfigureAwait(false);

                return new TopologyManager(configuration.ReplyToAddress, requestReplyClient);
            }
            catch (Exception e)
            {
                throw new CreateTopologyManagerException("Failed to create TopologyManager.", e);
            }
        }

        public async Task<IConsumer> CreateConsumerAsync(ConsumerConfiguration configuration, CancellationToken cancellationToken)
        {
            CheckState();

            return await CreateOnNewSession(
                session => new ConsumerBuilder(_loggerFactory, _transactionsManager, session).CreateAsync(configuration, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<IProducer> CreateProducerAsync(ProducerConfiguration configuration, CancellationToken cancellationToken)
        {
            CheckState();

            return await CreateOnNewSession(
                session => new ProducerBuilder(_loggerFactory, _transactionsManager, session, _messageIdPolicyFactory).CreateAsync(configuration, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<IAnonymousProducer> CreateAnonymousProducerAsync(AnonymousProducerConfiguration configuration, CancellationToken cancellationToken)
        {
            CheckState();

            return await CreateOnNewSession(
                session => new AnonymousProducerBuilder(_loggerFactory, _transactionsManager, session).CreateAsync(configuration, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<IRequestReplyClient> CreateRequestReplyClientAsync(RequestReplyClientConfiguration configuration, CancellationToken cancellationToken = default)
        {
            CheckState();

            return await CreateOnNewSession(
                session => new RequestReplyClientBuilder(_loggerFactory, session).CreateAsync(configuration, cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        internal Task<TransactionCoordinator> CreateTransactionCoordinator(CancellationToken cancellationToken)
        {
            return CreateOnNewSession(
                session => new TransactionCoordinatorBuilder(session).CreateAsync(cancellationToken),
                cancellationToken);
        }

        /// <summary>
        /// Creates the links on a session of their own. The caller can stop waiting at any time, but the exchange with the
        /// broker is carried on, and the session is ended only once it's over. Artemis doesn't cope with a session ended
        /// while it still owes an answer to a begin or an attach: it closes the connection, or stops responding on it.
        /// </summary>
        private async Task<T> CreateOnNewSession<T>(Func<Session, Task<T>> create, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var handover = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.Register(() => handover.TrySetCanceled(cancellationToken));
            _ = CreateAndHandOver(create, handover);
            return await handover.Task.ConfigureAwait(false);
        }

        private async Task CreateAndHandOver<T>(Func<Session, Task<T>> create, TaskCompletionSource<T> handover)
        {
            Session session = null;
            try
            {
                session = await new SessionBuilder(_connection).CreateAsync().ConfigureAwait(false);
                var result = await create(session).ConfigureAwait(false);
                if (!handover.TrySetResult(result))
                {
                    // The caller gave up in the meantime, nobody is going to use it
                    session.Abandon();
                }
            }
            catch (Exception e)
            {
                session?.Abandon();
                handover.TrySetException(e);
            }
        }

        private void CheckState()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(Connection));
            }

            if (_closed)
            {
                throw new ConnectionClosedException(_error?.Description ?? "The Connection was closed.", _error?.Condition);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;

            if (!_closed)
            {
                var tcs = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    _connection.AddClosedCallback((o, e) =>
                    {
                        if (e != null)
                        {
                            tcs.TrySetException(new AmqpException(e));
                        }
                        else
                        {
                            tcs.TrySetResult(null);
                        }
                    });
                    
                    // ReSharper disable once MethodHasAsyncOverload
                    _connection.Close(TimeSpan.Zero);

                    if (await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromMilliseconds(60_000))).ConfigureAwait(false) != tcs.Task)
                    {
                        tcs.TrySetException(new TimeoutException("Timeout waiting for connection to close."));
                    }
                    
                    await tcs.Task.ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    tcs.TrySetException(exception);
                }
            }

            _disposed = true;

            _connection.Closed -= OnConnectionClosed;
        }

        public event EventHandler<ConnectionClosedEventArgs> ConnectionClosed
        {
            add
            {
                if (!_closed)
                {
                    _connectionClosed += value;
                    return;
                }

                value(this, GetConnectionClosedEventArgs());
            }
            remove => _connectionClosed -= value;
        }

        // ReSharper disable once InconsistentNaming
        private event EventHandler<ConnectionClosedEventArgs> _connectionClosed;

        private void OnConnectionClosed(IAmqpObject sender, Error error)
        {
            _error = error;
            _closed = true;
            _connectionClosed?.Invoke(this, GetConnectionClosedEventArgs());
        }

        private ConnectionClosedEventArgs GetConnectionClosedEventArgs()
        {
            return new ConnectionClosedEventArgs(_error != null, _error?.ToString());
        }

#pragma warning disable CS0067
        public event EventHandler<ConnectionRecoveredEventArgs> ConnectionRecovered;
        public event EventHandler<ConnectionRecoveryErrorEventArgs> ConnectionRecoveryError;
#pragma warning restore CS0067
    }
}