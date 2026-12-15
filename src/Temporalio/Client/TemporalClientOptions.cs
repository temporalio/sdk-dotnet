using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Temporalio.Api.Enums.V1;

namespace Temporalio.Client
{
    /// <summary>
    /// Options for a <see cref="TemporalClient" />.
    /// </summary>
    public class TemporalClientOptions : ICloneable
    {
        /// <summary>
        /// Gets or sets the client namespace. Default is "default".
        /// </summary>
        public string Namespace { get; set; } = "default";

        /// <summary>
        /// Gets or sets the data converter. Default is
        /// <see cref="Converters.DataConverter.Default" />.
        /// </summary>
        public Converters.DataConverter DataConverter { get; set; } =
            Converters.DataConverter.Default;

        /// <summary>
        /// Gets or sets the interceptors to intercept client calls.
        /// </summary>
        /// <remarks>
        /// Earlier interceptors in the list wrap later ones. If the interceptor in the list also
        /// implements <see cref="Worker.Interceptors.IWorkerInterceptor" />, it will automatically
        /// be used when the worker is created.
        /// </remarks>
        public IReadOnlyCollection<Interceptors.IClientInterceptor>? Interceptors { get; set; }

        /// <summary>
        /// Gets or sets the logging factory used by loggers in Temporal.
        /// </summary>
        public ILoggerFactory LoggerFactory { get; set; } = NullLoggerFactory.Instance;

        /// <summary>
        /// Gets or sets the query rejection condition. This can be overridden on a per-query basis.
        /// </summary>
        public QueryRejectCondition? QueryRejectCondition { get; set; }

        /// <summary>
        /// Gets or sets the plugins.
        /// </summary>
        public IReadOnlyCollection<ITemporalClientPlugin>? Plugins { get; set; }

        /// <summary>
        /// Gets or sets the payload cache. Default is null, which means payloads are not cached.
        /// External Storage is currently the only user of the cache.
        /// </summary>
        /// <remarks>
        /// Calls made through the client record cache metrics tagged with the namespace. Workers
        /// created with the client use this cache and record cache metrics for their own tasks,
        /// tagged with the namespace and task queue.
        /// </remarks>
        /// <remarks>
        /// WARNING: This API is experimental and may change in the future.
        /// </remarks>
        public Converters.IPayloadCache? PayloadCache { get; set; }

        /// <summary>
        /// Create a shallow copy of these options.
        /// </summary>
        /// <returns>A shallow copy of these options.</returns>
        public virtual object Clone() => MemberwiseClone();
    }
}
