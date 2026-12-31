# Test guidelines

Most tests in this project run against a real Temporal Server. This server is a local dev server
that all tests share, or Temporal Cloud in CI. Some server reads are eventually consistent, and CI
machines are slower than development machines. Because of this, a test that passes on your machine
can fail in CI. Use this guide to write tests that give the same result on each run. Also use it to
fix tests that do not.

## Wait for a state, not for time

- Do not use `Task.Delay` or `Thread.Sleep` to wait for work to start, finish, or propagate.
- Use a delay only when elapsed time is the behavior under test. Write a comment that tells why.
- Before you write a wait, find what can race. Then wait for a condition that shows the expected
  state.
- If possible, wait for a notification from the code. Use a retry loop only when the code cannot
  send a notification.

## Use deterministic checks first

Many reads are consistent immediately after the write. Use these reads when they can show the
state that the test needs.

| To know that | Use |
| --- | --- |
| A workflow completed | `handle.GetResultAsync()` or `client.ExecuteWorkflowAsync(...)`. These calls wait for the result. |
| A workflow recorded an event | The workflow history. Call `handle.FetchHistoryEventsAsync()`, or use one of these `AssertMore` helpers: `HasEventEventuallyAsync`, `StartedEventuallyAsync`, `ChildStartedEventuallyAsync`, or `TaskFailureEventuallyAsync`. The history is strongly consistent. These helpers retry only because the workflow can still be in progress. |
| A workflow has a status or other data on the server | `handle.DescribeAsync()`. This call reads the record of that workflow. Do not list or count workflows to find a workflow when you know its ID. |
| A workflow has a value in its state | A query. |
| A workflow ran a handler | An update. `ExecuteUpdateAsync` returns after the handler completes. `StartUpdateAsync` with `new(WorkflowUpdateStage.Accepted)` returns after the workflow accepts the update. Do not use a signal for this. A signal call returns when the server records the signal, and the workflow can run the handler later. |
| Code in an activity, an interceptor, or a callback ran | A `TaskCompletionSource` that the code completes. The test waits for its task. If the code runs more than one time, use a channel. |
| A condition in a workflow is true | `Workflow.WaitConditionAsync` in the workflow. |
| A timer completed or a timeout occurred | The time-skipping environment. Use `WorkflowEnvironment.StartTimeSkippingAsync()` and `env.DelayAsync(...)`. |
| A metric has a value | `TestUtils.CaptureMetricMeter` or a different custom meter. Core records some metrics after the call returns to the test. Check these metrics in a retry. |
| A component is in an internal state | A field that the component sets when it goes into that state, for example a failure timestamp. Use internal state only when public APIs cannot show the behavior. |

Use the time-skipping environment only when the test is about workflow time. Each test starts its
own environment with `await using`. This environment is a different server, and it has fewer
features. A test that uses it cannot run on Temporal Cloud.

## Know which reads are eventually consistent

These reads can return old data for some time after a write:

- Visibility reads, with or without a search attribute filter: `ListWorkflowsAsync`,
  `CountWorkflowsAsync`, `ListActivitiesAsync`, `CountActivitiesAsync`, and `ListSchedulesAsync`.
  Two reads in sequence can give different results. For example, a count can include a run that
  the next list does not return.
- Schedule actions. A schedule can do a triggered or backfilled action after the RPC returns. Check
  `NumActions` and `RecentActions` from `DescribeAsync` in a retry.
- Worker Deployment routing. A change to the current or ramping version is in progress while
  `RoutingConfigUpdateState` is `InProgress`. After the change, call
  `TestUtils.WaitForRoutingConfigPropagationAsync`.
- Metrics that Core records after a server RPC.
- Background loops in the SDK or in an extension, for example a credential refresh loop.

## Write a retry correctly

`AssertMore.EventuallyAsync` and `AssertMore.EqualEventuallyAsync` do a check a maximum of 15
times, at 300 ms intervals. The total time is approximately 4.5 seconds. They retry only when the
check throws `Xunit.Sdk.XunitException`.

- Put the read and all of its assertions in one retry. Do not retry a proxy, such as a count, and
  then read the data outside the retry. The second read can give a different result.

  Incorrect. The count and the list are two different reads, and they can give different results:

  ```csharp
  await AssertMore.EqualEventuallyAsync(
      5L, async () => (await Client.CountWorkflowsAsync(query)).Count);
  var ids = new List<string>();
  await foreach (var wf in Client.ListWorkflowsAsync(query))
  {
      ids.Add(wf.Id);
  }
  Assert.Equal(5, ids.Count);
  ```

  Correct. The test retries one read together with its assertions:

  ```csharp
  var ids = await AssertMore.EventuallyAsync(async () =>
  {
      var found = new List<string>();
      await foreach (var wf in Client.ListWorkflowsAsync(query))
      {
          found.Add(wf.Id);
      }
      Assert.Equal(5, found.Count);
      return found;
  });
  ```

- Use xUnit assertions in a retry. LINQ `Single()` and `First()` throw
  `InvalidOperationException`, and this exception stops the retry immediately. Use
  `Assert.Single` instead.

  ```csharp
  var action = await AssertMore.EventuallyAsync(async () =>
  {
      var desc = await handle.DescribeAsync();
      Assert.Equal(1, desc.Info.NumActions);
      return Assert.Single(desc.Info.RecentActions).Action;
  });
  ```

- Some RPCs fail until the state propagates. For these RPCs, catch the `RpcException` in the retry.
  In the catch block, call `Assert.Fail`.
- Wait for a state that stays true, not for an event. For example, do not read a call count and
  then wait for the count to increase. The call can occur before the test reads the count. Wait for
  a value that records the result of the call.
- Assert the start state before the action that changes it. If the test passes after this, you
  know that the action caused the change.
- Make the retry window long enough for Temporal Cloud. To do this, increase `iterations`. Do not
  change the interval. Then the wait can still stop early on a fast server.
- Do not assert behavior that is not in the API documentation. For example, Temporal Cloud can
  return a next-page token for a partial last page. That token gives an empty page. The local
  server does not do this.

## Isolate tests that share a server

- Use a new task queue and new IDs in each test. For example, use `$"tq-{Guid.NewGuid()}"` and
  `$"workflow-{Guid.NewGuid()}"`.
- Filter each visibility query on a value that only this test uses. For example, filter on the
  task queue or the workflow ID. Other tests write to the same namespace.
- Each test must give the same result in any order of tests. Other tests can run at the same time
  as your test.
- Run each worker in `worker.ExecuteAsync(...)`. Then the worker stops when the test body ends.
- Delete schedules, Nexus endpoints, and other resources that the test creates outside a workflow.
  Do this in a `finally` block.

## Make rare paths deterministic

Some results change with timing that the test does not control. Do not accept only the result that
occurs most often. Force one path. Or, accept each result that the system allows. If you do this,
write a comment that tells why.

For example, a worker continues a run when the workflow is in its cache. When the workflow is not in
its cache, the worker replays the history. The server sends a task to the sticky queue of a worker
only after it sees a poller on that queue. Before this, the server sends the task to the normal task
queue with the full history. As a result, a slow machine can replay a run that a fast machine
continues.

Some behavior changes during replay. For example, the tracing interceptor does not create workflow
spans again during replay. If replay can change the result of the test, set
`MaxCachedWorkflows = 0` in the worker options. Then each workflow task replays the run.

## Show that a flake fix works

A test that passes many times in a loop does not show that a fix works. The race window can be too
small to cause a failure on a development machine.

1. Get the failure message and the stack trace from CI.
2. Find the other failures of the test in the CI history. This shows the number of failures and the
   date of the first failure. For example, use `gh run list --workflow ci.yml --status failure` and
   `gh run view <run-id> --log-failed`.
3. Find the race. Read the code on the two sides of the wait.
4. Make the race occur. To do this, add a temporary delay in the possible race window, or force the
   rare path.
5. If the temporary code causes analyzer errors, add `-p:RunAnalyzers=false` to the build command.
6. Make sure that the test fails with the same message as in CI.
7. Apply the fix.
8. Make sure that the test passes while the temporary code is in place.
9. Remove the temporary code.

## Test resources

- `TestUtils.FreePort()` releases the port before it returns. Another socket can then take the port
  before the test binds it. If the bind fails, try the bind again.
- Use the shutdown call that the API documentation identifies as permanent. For example, call only
  `HttpListener.Close`. `Stop` is a temporary pause. On macOS and Linux, a `Close` call after
  `Stop` binds the port again.
- Background work can hold an object by a weak reference. In this case, call `GC.KeepAlive` on the
  object at the end of the test. If you do not, the garbage collector can collect the object while
  the test waits.
