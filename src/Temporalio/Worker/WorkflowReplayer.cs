using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Temporalio.Bridge.Api.WorkflowActivation;
using Temporalio.Common;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Temporalio.Runtime;
using Temporalio.Worker.Interceptors;

#if NETCOREAPP3_0_OR_GREATER
using System.Runtime.CompilerServices;
#endif

namespace Temporalio.Worker
{
    /// <summary>
    /// Replayer to replay workflows from existing history.
    /// </summary>
    public class WorkflowReplayer
    {
        private readonly IReadOnlyCollection<ITemporalWorkerPlugin> plugins;

        /// <summary>
        /// Initializes a new instance of the <see cref="WorkflowReplayer"/> class. Note, some
        /// options validation is deferred until replay is attempted.
        /// </summary>
        /// <param name="options">Replayer options.</param>
        public WorkflowReplayer(WorkflowReplayerOptions options)
        {
            plugins = options.Plugins ?? Array.Empty<ITemporalWorkerPlugin>();
            foreach (var plugin in plugins)
            {
                plugin.ConfigureReplayer(options);
            }

            if (options.Workflows.Count == 0)
            {
                throw new ArgumentException("Must have at least one workflow");
            }
            Options = options;
        }

        /// <summary>
        /// Gets the options this replayer was created with.
        /// </summary>
        public WorkflowReplayerOptions Options { get; private init; }

        /// <summary>
        /// Replay a single workflow from the given history.
        /// </summary>
        /// <param name="history">History to replay.</param>
        /// <param name="throwOnReplayFailure">If true, the default, this will throw
        /// <see cref="InvalidWorkflowOperationException" /> on a workflow task failure
        /// (e.g. non-determinism). This has no effect on workflow failures which are not reported
        /// as part of replay.</param>
        /// <param name="cancellationToken">Cancellation token to stop the replay.</param>
        /// <returns>Result of the replay run.</returns>
        public async Task<WorkflowReplayResult> ReplayWorkflowAsync(
            WorkflowHistory history,
            bool throwOnReplayFailure = true,
            CancellationToken cancellationToken = default) =>
            (await ReplayWorkflowsAsync(new[] { history }, throwOnReplayFailure, cancellationToken).
                ConfigureAwait(false)).Single();

        /// <summary>
        /// Replay multiple workflows from the given histories.
        /// </summary>
        /// <param name="histories">Histories to replay.</param>
        /// <param name="throwOnReplayFailure">If true, which is not the default, this will throw
        /// <see cref="InvalidWorkflowOperationException" /> on a workflow task failure
        /// (e.g. non-determinism) as soon as it's encountered. This has no effect on workflow
        /// failures which are not reported as part of replay.</param>
        /// <param name="cancellationToken">Cancellation token to stop the replay.</param>
        /// <returns>Results of the replay runs.</returns>
        public Task<IEnumerable<WorkflowReplayResult>> ReplayWorkflowsAsync(
            IEnumerable<WorkflowHistory> histories,
            bool throwOnReplayFailure = false,
            CancellationToken cancellationToken = default)
        {
            Func<WorkflowReplayer, CancellationToken, Task<IEnumerable<WorkflowReplayResult>>> execute =
                (replayer, cancellationToken) =>
                    replayer.ReplayWorkflowsInternalAsync(histories, throwOnReplayFailure, cancellationToken);
            foreach (var plugin in plugins.Reverse())
            {
                var localExecute = execute;
                execute = (replayer, cancellationToken) =>
                    plugin.ReplayWorkflowsAsync(replayer, localExecute, cancellationToken);
            }

            return execute(this, cancellationToken);
        }

#if NETCOREAPP3_0_OR_GREATER
        /// <summary>
        /// Replay multiple workflows from the given histories.
        /// </summary>
        /// <param name="histories">Histories to replay.</param>
        /// <param name="throwOnReplayFailure">If true, which is not the default, this will throw
        /// <see cref="InvalidWorkflowOperationException" /> on a workflow task failure
        /// (e.g. non-determinism) as soon as it's encountered. This has no effect on workflow
        /// failures which are not reported as part of replay.</param>
        /// <param name="cancellationToken">Cancellation token to stop replaying.</param>
        /// <returns>Results of the replay runs.</returns>
        public async IAsyncEnumerable<WorkflowReplayResult> ReplayWorkflowsAsync(
            IAsyncEnumerable<WorkflowHistory> histories,
            bool throwOnReplayFailure = false,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Func<WorkflowReplayer, IAsyncEnumerable<WorkflowReplayResult>> execute = replayer =>
                replayer.ReplayWorkflowsInternalAsync(histories, throwOnReplayFailure);
            foreach (var plugin in plugins.Reverse())
            {
                var localExecute = execute;
                execute = replayer =>
                    plugin.ReplayWorkflowsAsync(replayer, localExecute, cancellationToken);
            }

            // We must have await foreach in here to make [EnumeratorCancellation] work
            var asyncEnum = execute(this);
            await foreach (var res in asyncEnum.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return res;
            }
        }

        private async IAsyncEnumerable<WorkflowReplayResult> ReplayWorkflowsInternalAsync(
            IAsyncEnumerable<WorkflowHistory> histories,
            bool throwOnReplayFailure,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            using (var runner = new WorkflowHistoryRunner(Options, throwOnReplayFailure))
            using (var shutdownTokenSource = new CancellationTokenSource())
            {
                var workerTask = Task.Run(
                    () => runner.RunWorkerAsync(shutdownTokenSource.Token), CancellationToken.None);
                try
                {
                    var results = new List<WorkflowReplayResult>();
                    await foreach (var history in histories.ConfigureAwait(false))
                    {
                        // Run until complete or cancelled, throw if cancelled, yield if complete
                        var runTask = runner.RunWorkflowAsync(history);
                        await Task.WhenAny(
                            Task.Delay(Timeout.Infinite, cancellationToken),
                            runTask).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        yield return await runTask.ConfigureAwait(false);
                    }
                }
                finally
                {
                    // Cancel and wait on complete
                    shutdownTokenSource.Cancel();
                    await workerTask.ConfigureAwait(false);
                }
            }
        }
#endif

        private async Task<IEnumerable<WorkflowReplayResult>> ReplayWorkflowsInternalAsync(
            IEnumerable<WorkflowHistory> histories,
            bool throwOnReplayFailure,
            CancellationToken cancellationToken)
        {
            // We could stream the results, but since the method wants them all anyways, a list is
            // ok
            using (var runner = new WorkflowHistoryRunner(Options, throwOnReplayFailure))
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                var workerTask = Task.Run(() => runner.RunWorkerAsync(cts.Token), CancellationToken.None);
                try
                {
                    var results = new List<WorkflowReplayResult>();
                    foreach (var history in histories)
                    {
                        results.Add(await runner.RunWorkflowAsync(history).ConfigureAwait(false));
                    }
                    return results;
                }
                finally
                {
                    // Cancel and wait on complete
                    cts.Cancel();
                    await workerTask.ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Runner for workflow history.
        /// </summary>
        internal class WorkflowHistoryRunner : IDisposable
        {
            private readonly bool throwOnReplayFailure;
            private readonly Bridge.WorkerReplayer bridgeReplayer;
            private readonly WorkflowWorker workflowWorker;
            private WorkflowHistory? lastHistory;
            private TaskCompletionSource<WorkflowReplayResult>? pendingResult;

            /// <summary>
            /// Initializes a new instance of the <see cref="WorkflowHistoryRunner"/> class.
            /// </summary>
            /// <param name="options">Replayer options.</param>
            /// <param name="throwOnReplayFailure">Whether to throw on failure.</param>
            public WorkflowHistoryRunner(WorkflowReplayerOptions options, bool throwOnReplayFailure)
            {
                this.throwOnReplayFailure = throwOnReplayFailure;
                var runtime = options.Runtime ?? TemporalRuntime.Default;
                bridgeReplayer = new Bridge.WorkerReplayer(runtime.Runtime, options);
                try
                {
                    // Create workflow worker
                    workflowWorker = new WorkflowWorker(
                        new(
                            BridgeWorker: bridgeReplayer.Worker,
                            Namespace: options.Namespace,
                            TaskQueue: options.TaskQueue,
                            Workflows: options.Workflows,
                            DataConverter: TemporalTransferTypePayloadConverter.Wrap(
                                options.DataConverter).WithPayloadCache(null),
                            Interceptors: options.Interceptors ?? Array.Empty<IWorkerInterceptor>(),
                            LoggerFactory: options.LoggerFactory,
                            WorkflowInstanceFactory: options.WorkflowInstanceFactory,
                            DebugMode: options.DebugMode,
                            DisableWorkflowTracingEventListener: options.DisableWorkflowTracingEventListener,
                            WorkflowStackTrace: WorkflowStackTrace.None,
                            OnTaskStarting: options.OnTaskStarting,
                            OnTaskCompleted: options.OnTaskCompleted,
                            RuntimeMetricMeter: new(() => runtime.MetricMeter),
                            WorkerLevelFailureExceptionTypes: options.WorkflowFailureExceptionTypes,
                            DisableEagerActivityExecution: false,
                            PatchActivationCallback: null,
                            AssertValidLocalActivity: _ => { },
                            DefaultVersioningBehavior: null,
                            DeploymentOptions: null),
                        (runId, removeFromCache) => SetResult(removeFromCache));
                }
                catch
                {
                    bridgeReplayer.Dispose();
                    throw;
                }
            }

            /// <summary>
            /// Finalizes an instance of the <see cref="WorkflowHistoryRunner"/> class.
            /// </summary>
            ~WorkflowHistoryRunner() => Dispose(false);

            /// <inheritdoc/>
            public void Dispose()
            {
                Dispose(true);
                GC.SuppressFinalize(this);
            }

            /// <summary>
            /// Run the worker. This won't return until worker is complete or cancelled.
            /// </summary>
            /// <param name="token">Token to cancel.</param>
            /// <returns>Task for completion.</returns>
            public async Task RunWorkerAsync(CancellationToken token)
            {
                try
                {
                    using (token.Register(bridgeReplayer.Worker.InitiateShutdown))
                    {
                        await workflowWorker.ExecuteAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
#pragma warning disable CA1031 // Intentionally swallow all exceptions to finalizing shutdown
                    try
                    {
                        await bridgeReplayer.Worker.FinalizeShutdownAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Ignore finalization errors, worker will be dropped Rust side anyways
                    }
#pragma warning restore CA1031
                }
            }

            /// <summary>
            /// Run a single workflow history.
            /// </summary>
            /// <param name="history">History to run.</param>
            /// <returns>Task for result.</returns>
            public Task<WorkflowReplayResult> RunWorkflowAsync(WorkflowHistory history)
            {
                lastHistory = history;
                pendingResult = new();
                bridgeReplayer.PushHistory(history.Id, new() { Events = { history.Events } });
#pragma warning disable VSTHRD003 // Our own completion source's task
                return pendingResult.Task;
#pragma warning restore VSTHRD003
            }

            /// <summary>
            /// Dispose the worker.
            /// </summary>
            /// <param name="disposing">Whether disposing.</param>
            protected virtual void Dispose(bool disposing)
            {
                if (disposing)
                {
                    bridgeReplayer.Worker.Dispose();
                    bridgeReplayer.Dispose();
                }
            }

            private void SetResult(RemoveFromCache removeFromCache)
            {
                Exception? failure = null;
                if (removeFromCache.Reason == RemoveFromCache.Types.EvictionReason.Nondeterminism)
                {
                    failure = new WorkflowNondeterminismException(
                        $"{removeFromCache.Reason}: {removeFromCache.Message}");
                }
                else if (removeFromCache.Reason != RemoveFromCache.Types.EvictionReason.CacheFull &&
                    removeFromCache.Reason != RemoveFromCache.Types.EvictionReason.LangRequested)
                {
                    failure = new InvalidWorkflowOperationException(
                        $"{removeFromCache.Reason}: {removeFromCache.Message}");
                }
                if (failure != null && throwOnReplayFailure)
                {
                    pendingResult!.SetException(failure);
                }
                else
                {
                    pendingResult!.SetResult(new(lastHistory!, failure));
                }
            }
        }
    }
}
