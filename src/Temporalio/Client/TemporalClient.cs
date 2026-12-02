using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Temporalio.Converters;
using Temporalio.Runtime;

namespace Temporalio.Client
{
    /// <summary>
    /// Client for a Temporal namespace.
    /// </summary>
    /// <remarks>
    /// Clients are thread-safe and are encouraged to be reused to properly reuse the underlying
    /// connection.
    /// </remarks>
    public partial class TemporalClient : ITemporalClient
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="TemporalClient"/> class from an existing
        /// connection.
        /// </summary>
        /// <param name="connection">Connection for this client.</param>
        /// <param name="options">Options for this client.</param>
        /// <exception cref="ArgumentException">
        /// If both <see cref="TemporalClientOptions.PayloadCache" /> and
        /// <see cref="TemporalClientOptions.DisablePayloadCache" /> are set.
        /// </exception>
        public TemporalClient(ITemporalConnection connection, TemporalClientOptions options)
        {
            options = (TemporalClientOptions)options.Clone();
            if (options.Plugins != null)
            {
                foreach (var plugin in options.Plugins)
                {
                    plugin.ConfigureClient(options);
                }
            }

            if (options.PayloadCache != null && options.DisablePayloadCache)
            {
                throw new ArgumentException(
                    "PayloadCache and DisablePayloadCache cannot both be set.", nameof(options));
            }

            var payloadCache = options.PayloadCache == null ? null : new MetricsPayloadCache(
                options.PayloadCache,
                new(() => (connection.Options.Runtime ?? TemporalRuntime.Default).Runtime),
                new Dictionary<string, object>() { { "namespace", options.Namespace } });
            options.DataConverter = TemporalTransferTypePayloadConverter.Wrap(options.DataConverter)
                .WithPayloadCache(payloadCache);
            Connection = connection;
            Options = options;
            OutboundInterceptor = NewOutboundInterceptor(impl => impl);
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="TemporalClient"/> class sharing another
        /// client's connection and already-configured options, with an extra innermost interceptor.
        /// </summary>
        /// <param name="client">Client to share connection and options with.</param>
        /// <param name="interceptImpl">Function wrapping the client's base implementation, beneath
        /// all configured interceptors.</param>
        internal TemporalClient(
            TemporalClient client,
            Func<Interceptors.ClientOutboundInterceptor, Interceptors.ClientOutboundInterceptor> interceptImpl)
        {
            Connection = client.Connection;
            // Options are reused rather than passed through the public constructor so plugins do
            // not configure them a second time.
            Options = client.Options;
            OutboundInterceptor = NewOutboundInterceptor(interceptImpl);
        }

        /// <inheritdoc />
        public IBridgeClientProvider BridgeClientProvider => Connection;

        /// <inheritdoc />
        public ITemporalConnection Connection { get; private init; }

        /// <inheritdoc />
        public WorkflowService WorkflowService => Connection.WorkflowService;

        /// <inheritdoc />
        public OperatorService OperatorService => Connection.OperatorService;

        /// <inheritdoc />
        public TemporalClientOptions Options { get; private init; }

        /// <inheritdoc />
        public Interceptors.ClientOutboundInterceptor OutboundInterceptor { get; private init; }

        /// <summary>
        /// Gets a fixed set of retry-only RPC options.
        /// </summary>
        protected internal static RpcOptions RetryRpcOptions { get; } = new RpcOptions() { Retry = true };

        /// <summary>
        /// Connect to a Temporal namespace.
        /// </summary>
        /// <param name="options">Options for connecting.</param>
        /// <returns>The connected client.</returns>
        public static async Task<TemporalClient> ConnectAsync(
            TemporalClientConnectOptions options)
        {
            Func<TemporalClientConnectOptions, Task<TemporalConnection>> connect = TemporalConnection.ConnectAsync;
            if (options.Plugins != null)
            {
                foreach (var plugin in options.Plugins.Reverse())
                {
                    var localConnect = connect;
                    connect = connectOptions => plugin.ConnectAsync(connectOptions, localConnect);
                }
            }
            return new(
                await connect(options).ConfigureAwait(false),
                options.ToClientOptions());
        }

        /// <summary>
        /// Create a client to a Temporal namespace that does not connect until first call.
        /// Unconnected lazy clients cannot be used by workers. If an initial client connection
        /// fails, it will be retried next time it is needed.
        /// </summary>
        /// <param name="options">Options for connecting.</param>
        /// <returns>The not-yet-connected client.</returns>
        public static TemporalClient CreateLazy(TemporalClientConnectOptions options) =>
            new(TemporalConnection.CreateLazy(options), options.ToClientOptions());

        /// <summary>
        /// Get a default set of retry options given the optional options. This will not mutate the
        /// given options. This only sets retry if original options are not present or they have not
        /// already set a retry.
        /// </summary>
        /// <param name="origOptions">Original options to use as a base for the return.</param>
        /// <returns>Options with default retry set.</returns>
        protected internal static RpcOptions DefaultRetryOptions(RpcOptions? origOptions)
        {
            // Override retry if there are options but that is unset
            if (origOptions == null)
            {
                return RetryRpcOptions;
            }
            else if (origOptions.Retry != null)
            {
                return origOptions;
            }
            var newOptions = (RpcOptions)origOptions.Clone();
            newOptions.Retry = true;
            return newOptions;
        }

        // Rebuilt rather than shared per client so handles created through the chain reference
        // this client.
        private Interceptors.ClientOutboundInterceptor NewOutboundInterceptor(
            Func<Interceptors.ClientOutboundInterceptor, Interceptors.ClientOutboundInterceptor> interceptImpl)
        {
            // Wrapped beneath configured interceptors so internal option values it sets cannot be
            // dropped by an interceptor that replaces the options rather than cloning them.
            var interceptor = interceptImpl(new Impl(this));
            // Build from interceptors in reverse
            if (Options.Interceptors != null)
            {
                interceptor = Options.Interceptors.Reverse().Aggregate(
                    interceptor, (v, impl) => impl.InterceptClient(v));
            }
            return interceptor;
        }

        internal partial class Impl : Interceptors.ClientOutboundInterceptor
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="Impl"/> class.
            /// </summary>
            /// <param name="client">Client to use.</param>
            public Impl(TemporalClient client) => Client = client;

            /// <summary>
            /// Gets the client.
            /// </summary>
            internal TemporalClient Client { get; init; }
        }
    }
}
