using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Temporalio.Common;
using Temporalio.Converters;
using Temporalio.Worker.Interceptors;

namespace Temporalio.Worker
{
    /// <summary>
    /// Worker for running Temporal workflows and/or activities. This intentionally matches
    /// <c>Microsoft.Extensions.Hosting.BackgroundService</c> structure.
    /// </summary>
    public class TemporalWorker : IDisposable
    {
#pragma warning disable CA2213 // disposing is done inside disposer
        private readonly object clientLock = new();
        private readonly ActivityWorker? activityWorker;
        private readonly WorkflowWorker? workflowWorker;
        private readonly NexusWorker? nexusWorker;
        private readonly IReadOnlyCollection<ITemporalWorkerPlugin> plugins;
        private IWorkerClient client;
        private DataConverter dataConverter;
        private int started;
        private Disposer? disposer;
#pragma warning restore CA2213

        /// <summary>
        /// Initializes a new instance of the <see cref="TemporalWorker"/> class. The options must
        /// have a task queue set and at least one workflow or activity.
        /// </summary>
        /// <param name="client">
        /// Client for this workflow. This is implemented by the commonly used
        /// <see cref="Client.ITemporalClient" />.
        /// </param>
        /// <param name="options">Options for the worker.</param>
        public TemporalWorker(IWorkerClient client, TemporalWorkerOptions options)
        {
            bool workflowTracingEventListenerEnabled = false;
            try
            {
                this.client = client;
                var loggerFactory = options.LoggerFactory ?? client.Options.LoggerFactory;
                // Clone the options to discourage mutation (but we aren't completely disabling mutation
                // on the Options field herein).
                Options = (TemporalWorkerOptions)options.Clone();

                var localPlugins = client.Options.Plugins?.OfType<ITemporalWorkerPlugin>() ?? Enumerable.Empty<ITemporalWorkerPlugin>();
                if (Options.Plugins != null)
                {
                    localPlugins = localPlugins.Concat(Options.Plugins);
                }
                plugins = localPlugins.ToList();

                foreach (var plugin in plugins)
                {
                    plugin.ConfigureWorker(Options);
                }

                // Ensure later accesses use the modified version of options.
                options = Options;

                var bridgeClient = client.BridgeClientProvider.BridgeClient ??
                                   throw new InvalidOperationException("Cannot use unconnected lazy client for worker");

                if (options.Activities.Count == 0 && options.Workflows.Count == 0 && options.NexusServices.Count == 0)
                {
                    throw new ArgumentException("Must have at least one workflow, activity, or Nexus service");
                }

                BridgeWorker = new(
                    (Bridge.Client)bridgeClient,
                    client.Options.Namespace,
                    options,
                    loggerFactory,
                    client.Options.Plugins,
                    client.Options.DataConverter.ExternalStorage?.GetDistinctDriverTypes());

                MetricMeter = MetricMeterBridge.LazyFromRuntime(BridgeWorker.Runtime);

                dataConverter = CreateDataConverter(client);

                // Interceptors are the client interceptors that implement IWorkerInterceptor followed
                // by the explicitly provided ones in options.
                var interceptors = client.Options.Interceptors?.OfType<IWorkerInterceptor>() ??
                                   Enumerable.Empty<IWorkerInterceptor>();
                if (Options.Interceptors != null)
                {
                    interceptors = interceptors.Concat(Options.Interceptors);
                }

                Interceptors = interceptors.ToList();

                // Enable workflow task tracing if needed
                if (!options.DisableWorkflowTracingEventListener && options.Workflows.Count > 0)
                {
                    WorkflowTracingEventListener.Instance.Register();
                    workflowTracingEventListenerEnabled = true;
                }

                // Create workers
                if (options.Activities.Count > 0)
                {
                    activityWorker = new(this);
                }

                if (options.Workflows.Count > 0)
                {
                    workflowWorker = new(new(
                        BridgeWorker: BridgeWorker,
                        Namespace: client.Options.Namespace,
                        TaskQueue: options.TaskQueue!,
                        Workflows: options.Workflows,
                        DataConverter: DataConverter,
                        Interceptors: Interceptors,
                        LoggerFactory: loggerFactory,
                        WorkflowInstanceFactory: options.WorkflowInstanceFactory,
                        DebugMode: options.DebugMode,
                        DisableWorkflowTracingEventListener: options.DisableWorkflowTracingEventListener,
                        WorkflowStackTrace: options.WorkflowStackTrace,
                        OnTaskStarting: options.OnTaskStarting,
                        OnTaskCompleted: options.OnTaskCompleted,
                        RuntimeMetricMeter: MetricMeter,
                        WorkerLevelFailureExceptionTypes: options.WorkflowFailureExceptionTypes,
                        DisableEagerActivityExecution: options.DisableEagerActivityExecution,
                        PatchActivationCallback: options.PatchActivationCallback,
                        AssertValidLocalActivity: (activityType) => (activityWorker ??
                                                                     throw new InvalidOperationException(
                                                                         $"Activity {activityType} is not registered on this worker," +
                                                                         $" no available activities."))
                            .AssertValidActivity(activityType),
                        DefaultVersioningBehavior: options.DeploymentOptions?.DefaultVersioningBehavior,
                        DeploymentOptions: options.DeploymentOptions));
                }

                if (options.NexusServices.Count > 0)
                {
                    nexusWorker = new(this);
                }

                disposer = new Disposer(activityWorker, BridgeWorker, workflowTracingEventListenerEnabled);
            }
            catch (Exception)
            {
                activityWorker?.Dispose();
                BridgeWorker?.Dispose();
                if (workflowTracingEventListenerEnabled)
                {
                    WorkflowTracingEventListener.Instance.Unregister();
                }
                throw;
            }
        }

        /// <summary>
        /// Finalizes an instance of the <see cref="TemporalWorker"/> class.
        /// </summary>
        ~TemporalWorker() => Dispose(false);

        /// <summary>
        /// Gets the options this worker was created with.
        /// </summary>
        public TemporalWorkerOptions Options { get; }

        /// <summary>
        /// Gets or sets the client for this worker.
        /// </summary>
        /// <remarks>
        /// When this property is set, it actually replaces the underlying client that is being used
        /// by the worker. This means subsequent calls by the worker to Temporal (e.g. responding
        /// task completion, activity heartbeat, etc) will be on this new client, but outstanding
        /// calls will not be immediately interrupted.
        /// </remarks>
        /// <remarks>
        /// When setting this value, the previous client will no longer apply for eager workflow
        /// start. This new client will now be registered with this worker for eager workflow start.
        /// </remarks>
        /// <remarks>
        /// The worker uses the payload cache of the client whose data converter it is using. Parts
        /// of the worker that took the data converter when the worker was created, such as
        /// workflows, keep using the data converter and payload cache of that original client.
        /// </remarks>
        public IWorkerClient Client
        {
            get
            {
                lock (clientLock)
                {
                    return client;
                }
            }

            set
            {
                var bridgeClient = value.BridgeClientProvider.BridgeClient ??
                    throw new InvalidOperationException("Cannot use unconnected lazy client for worker");
                lock (clientLock)
                {
                    BridgeWorker.ReplaceClient((Bridge.Client)bridgeClient);
                    client = value;
                    dataConverter = CreateDataConverter(value);
                }
            }
        }

        /// <summary>
        /// Gets or sets the underlying bridge worker.
        /// </summary>
        /// <remarks>
        /// Setter only visible for testing.
        /// </remarks>
        internal Bridge.Worker BridgeWorker { get; set; }

        /// <summary>
        /// Gets the set of interceptors in the order they should be applied.
        /// </summary>
        internal IReadOnlyCollection<IWorkerInterceptor> Interceptors { get; }

        /// <summary>
        /// Gets the logger factory.
        /// </summary>
        internal ILoggerFactory LoggerFactory =>
            Options.LoggerFactory ?? Client.Options.LoggerFactory;

        /// <summary>
        /// Gets the lazy metric meter.
        /// </summary>
        internal Lazy<MetricMeter> MetricMeter { get; }

        /// <summary>
        /// Gets the client's data converter with this worker's payload cache, which records cache
        /// metrics for the worker's own tasks.
        /// </summary>
        internal DataConverter DataConverter
        {
            get
            {
                lock (clientLock)
                {
                    return dataConverter;
                }
            }
        }

        /// <summary>
        /// Run this worker until failure or cancelled.
        /// </summary>
        /// <remarks>
        /// This intentionally matches
        /// <c>Microsoft.Extensions.Hosting.BackgroundService.ExecuteAsync</c>.
        /// <para>
        /// When shutting down, the worker will cancel and wait for completion for all executing
        /// activities. If an activity does not properly respond to cancellation, this may never
        /// return.
        /// </para>
        /// </remarks>
        /// <param name="stoppingToken">Cancellation token to stop the worker.</param>
        /// <returns>
        /// Task that will never succeed, only fail. When the task is complete, the worker has
        /// completed shutdown.
        /// </returns>
        /// <exception cref="InvalidOperationException">Already started.</exception>
        /// <exception cref="OperationCanceledException">Cancellation requested.</exception>
        /// <exception cref="Exception">Fatal worker failure.</exception>
        public Task ExecuteAsync(CancellationToken stoppingToken) =>
            ExecuteInternalAsync<ValueTuple>(null, stoppingToken);

        /// <summary>
        /// Run this worker until failure, cancelled, or task from given function completes.
        /// </summary>
        /// <remarks>
        /// When shutting down, the worker will cancel and wait for completion for all executing
        /// activities. If an activity does not properly respond to cancellation, this may never
        /// return.
        /// </remarks>
        /// <param name="untilComplete">
        /// If the task returned from this function completes, the worker will shutdown
        /// propagating exception as necessary.
        /// </param>
        /// <param name="stoppingToken">Cancellation token to stop the worker.</param>
        /// <returns>
        /// When the task is complete, the worker has completed shutdown.
        /// </returns>
        /// <exception cref="InvalidOperationException">Already started.</exception>
        /// <exception cref="OperationCanceledException">Cancellation requested.</exception>
        /// <exception cref="Exception">Fatal worker failure.</exception>
        public Task ExecuteAsync(
            Func<Task> untilComplete, CancellationToken stoppingToken = default) =>
            ExecuteInternalAsync(
                async () =>
                {
                    await untilComplete().ConfigureAwait(false);
                    return ValueTuple.Create();
                },
                stoppingToken);

        /// <summary>
        /// Run this worker until failure, cancelled, or task from given function completes.
        /// </summary>
        /// <remarks>
        /// When shutting down, the worker will cancel and wait for completion for all executing
        /// activities. If an activity does not properly respond to cancellation, this may never
        /// return.
        /// </remarks>
        /// <typeparam name="TResult">Result of given function's task.</typeparam>
        /// <param name="untilComplete">
        /// If the task returned from this function completes, the worker will shutdown
        /// (propagating) exception as necessary.
        /// </param>
        /// <param name="stoppingToken">Cancellation token to stop the worker.</param>
        /// <returns>
        /// When the task is complete, the worker has completed shutdown.
        /// </returns>
        /// <exception cref="InvalidOperationException">Already started.</exception>
        /// <exception cref="OperationCanceledException">Cancellation requested.</exception>
        /// <exception cref="Exception">Fatal worker failure.</exception>
        public Task<TResult> ExecuteAsync<TResult>(
            Func<Task<TResult>> untilComplete, CancellationToken stoppingToken = default) =>
            ExecuteInternalAsync(untilComplete, stoppingToken);

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Dispose the worker.
        /// </summary>
        /// <param name="disposing">Whether disposing.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Exchange(ref disposer, null)?.Dispose();
            }
        }

        /// <summary>
        /// Create the given client's data converter with this worker's payload cache.
        /// </summary>
        /// <param name="workerClient">Client whose data converter and payload cache to use.</param>
        /// <returns>The data converter.</returns>
        private DataConverter CreateDataConverter(IWorkerClient workerClient)
        {
            var clientOptions = workerClient.Options;
            if (clientOptions.PayloadCache == null)
            {
                return clientOptions.DataConverter.WithPayloadCache(null);
            }
            var runtime = BridgeWorker.Runtime;
            return clientOptions.DataConverter.WithPayloadCache(new(
                new MetricsPayloadCache(
                    clientOptions.PayloadCache,
                    new(() => runtime),
                    new Dictionary<string, object>()
                    {
                        { "namespace", clientOptions.Namespace },
                        { "task_queue", Options.TaskQueue! },
                    }),
                clientOptions.Namespace));
        }

        private Task<TResult> ExecuteInternalAsync<TResult>(
            Func<Task<TResult>>? untilComplete, CancellationToken stoppingToken)
        {
            Func<TemporalWorker, CancellationToken, Task<TResult>> execute = (worker, token) =>
                worker.ExecuteWithPluginsAsync(untilComplete, token);
            foreach (var plugin in plugins.Reverse())
            {
                var localExecute = execute;
                execute = (worker, token) => plugin.RunWorkerAsync(worker, localExecute, token);
            }

            return execute(this, stoppingToken);
        }

        private async Task<TResult> ExecuteWithPluginsAsync<TResult>(
            Func<Task<TResult>>? untilComplete, CancellationToken stoppingToken)
        {
            if (Interlocked.Exchange(ref started, 1) != 0)
            {
                throw new InvalidOperationException("Already started");
            }

            // Take ownership of the disposer to make sure the workers aren't disposed before completion of this function
            using var disposer = Interlocked.Exchange(ref this.disposer, null);
            if (disposer == null)
            {
                throw new ObjectDisposedException(GetType().Name);
            }

            // Check that the worker is valid
            await BridgeWorker.ValidateAsync().ConfigureAwait(false);

            var tasks = new List<Task>()
            {
                // Create a task that will complete on cancellation
                Task.Delay(Timeout.Infinite, stoppingToken),
            };

            // If there is a user-provided task, add it
            var userTask = untilComplete?.Invoke();
            if (userTask != null)
            {
                tasks.Add(userTask);
            }

            // Start workers. We intentionally don't pass cancellation tokens to the individual
            // workers because they are expected to react to polling shutdown and, in the activity
            // worker's case, gracefully shutdown still-running tasks.
            var pollTasks = new List<Task>();
            Task? activityWorkerTask = null;
            if (activityWorker != null)
            {
                activityWorkerTask = activityWorker.ExecuteAsync();
                tasks.Add(activityWorkerTask);
                pollTasks.Add(activityWorkerTask);
            }
            Task? workflowWorkerTask = null;
            if (workflowWorker != null)
            {
                workflowWorkerTask = workflowWorker.ExecuteAsync();
                tasks.Add(workflowWorkerTask);
                pollTasks.Add(workflowWorkerTask);
            }
            Task? nexusWorkerTask = null;
            if (nexusWorker != null)
            {
                nexusWorkerTask = nexusWorker.ExecuteAsync();
                tasks.Add(nexusWorkerTask);
                pollTasks.Add(nexusWorkerTask);
            }

            // Wait until any of the tasks complete including cancellation
            var task = await Task.WhenAny(tasks).ConfigureAwait(false);
            var logger = LoggerFactory.CreateLogger<TemporalWorker>();
            using (logger.BeginScope(new Dictionary<string, object>
            {
                ["TaskQueue"] = Options.TaskQueue!,
            }))
            {
                if (pollTasks.Contains(task))
                {
                    logger.LogInformation("Worker cancelled, shutting down");
                }
                else if (task == userTask)
                {
                    logger.LogInformation("User task completed, shutting down");
                }
                else if (task.Exception != null)
                {
                    logger.LogError(task.Exception, "Worker failed, shutting down");
                }
            }

            // Start shutdown
            BridgeWorker.InitiateShutdown();

            // If the poll task actually completed with an exception to cause this shutdown, we need
            // to run that poll task again after shutdown since it needs to handle post-shutdown
            // messages. We do this my simply adding another execute to poll tasks. The regular task
            // list will still have the original one that threw which we need later.
            if (activityWorkerTask?.Exception != null)
            {
                pollTasks.Add(activityWorker!.ExecuteAsync());
            }
            if (workflowWorkerTask?.Exception != null)
            {
                pollTasks.Add(workflowWorker!.ExecuteAsync());
            }
            if (nexusWorkerTask?.Exception != null)
            {
                pollTasks.Add(nexusWorker!.ExecuteAsync());
            }

            // Tell all activities the worker is shutting down
            activityWorker?.NotifyShutdown();

            // Wait for all poll tasks to be complete. We ignore the exception because the original
            // poll tasks remain in the regular task list that will be waited again below.
#pragma warning disable CA1031 // Intentionally swallow all exceptions
            try
            {
                await Task.WhenAll(pollTasks).ConfigureAwait(false);
            }
            catch
            {
            }
#pragma warning restore CA1031

            // If the token is not already cancelled, we want to remove that from the tasks to be
            // waited on
            if (!tasks[0].IsCompleted)
            {
                tasks.RemoveAt(0);
            }

            // If the user task is not already completed, we want to remove that from the tasks to
            // be waited on
            if (userTask != null && !userTask.IsCompleted)
            {
                tasks.Remove(userTask);
            }

            // Now wait for all of the tasks to complete. This will collect exceptions from them all
            // and throw them as aggregate.
            try
            {
                // Unless the user-provided task completed successfully, this is essentially
                // guaranteed to throw since it will contain one of the tasks from the WhenAny
                // that threw
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            finally
            {
#pragma warning disable CA1031 // Intentionally swallow all exceptions to finalizing shutdown
                try
                {
                    await BridgeWorker.FinalizeShutdownAsync().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    // Ignore finalization errors, worker will be dropped Rust side anyways
                    logger.LogWarning(e, "Worker finalization failed");
                }
#pragma warning restore CA1031
            }
            // If there is a user task, return the value, otherwise return a default form of it. We
            // can trust that the default value is always non-null in no-user-task scenarios based
            // on the callers in this class using ValueTuple.
            if (userTask != null)
            {
                return await userTask.ConfigureAwait(false);
            }
#pragma warning disable CS8603 // We know this is never nullable in a no-user-task scenario
            return default;
#pragma warning restore CS8603
        }

        // This class encapsulates dispose work so we can decide to do it either on Dispose() or the end of ExecuteInternalAsync().
        private class Disposer : IDisposable
        {
            private readonly ActivityWorker? activityWorker;
            private readonly Bridge.Worker bridgeWorker;
            private readonly bool workflowTracingEventListenerEnabled;
            private int isDisposed;

            public Disposer(ActivityWorker? activityWorker, Bridge.Worker bridgeWorker, bool workflowTracingEventListenerEnabled)
            {
                this.activityWorker = activityWorker;
                this.bridgeWorker = bridgeWorker;
                this.workflowTracingEventListenerEnabled = workflowTracingEventListenerEnabled;
            }

            ~Disposer() => Dispose(false);

            public void Dispose()
            {
                Dispose(true);
                GC.SuppressFinalize(this);
            }

            protected virtual void Dispose(bool disposing)
            {
                if (Interlocked.Exchange(ref isDisposed, 1) == 0)
                {
                    if (disposing)
                    {
                        activityWorker?.Dispose();
                        bridgeWorker.Dispose();
                    }

                    // Remove task tracing if not disabled and there are workflows present
                    if (workflowTracingEventListenerEnabled)
                    {
                        WorkflowTracingEventListener.Instance.Unregister();
                    }
                }
            }
        }
    }
}
