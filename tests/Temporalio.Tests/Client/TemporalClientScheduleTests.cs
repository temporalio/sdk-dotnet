namespace Temporalio.Tests.Client;

using System.Collections.Generic;
using Google.Protobuf.WellKnownTypes;
using Temporalio.Api.Enums.V1;
using Temporalio.Client.Schedules;
using Temporalio.Common;
using Temporalio.Converters;
using Temporalio.Exceptions;
using Xunit;

public class TemporalClientScheduleTests : WorkflowEnvironmentTestBase, IAsyncLifetime
{
    private readonly List<ScheduleHandle> createdSchedules = new();

    public TemporalClientScheduleTests(ITestOutputHelper output, WorkflowEnvironment env)
        : base(output, env)
    {
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    // Deleting in teardown rather than at the end of each test ensures a failed assertion
    // cannot leak a schedule into the shared namespace.
    public async ValueTask DisposeAsync()
    {
        try
        {
            // Keep going after a failed delete so one failure does not leak the remaining
            // schedules, then rethrow so the cleanup failure is not hidden.
            var errors = new List<Exception>();
            foreach (var handle in createdSchedules)
            {
                try
                {
                    await handle.DeleteAsync();
                }
#pragma warning disable CA1031 // Rethrown below in an AggregateException
                catch (Exception e)
#pragma warning restore CA1031
                {
                    errors.Add(e);
                }
            }
            if (errors.Count > 0)
            {
                throw new AggregateException(errors);
            }
        }
        finally
        {
            // xUnit calls only DisposeAsync when a test class has both, so the base class's
            // Dispose must be invoked here.
            Dispose();
            GC.SuppressFinalize(this);
        }
    }

    [Fact]
    [CloudTestExclusion(
        CloudTestExclusionReason.NeedsCloudAdaptation,
        "Requires custom search attributes that the Cloud harness does not provision.")]
    public async Task CreateScheduleAsync_Basics_Succeeds()
    {
        // Create a schedule with a lot of stuff
        var arg = new KSWorkflowParams(new KSAction(Result: new("some result")));
        var action = ScheduleActionStartWorkflow.Create(
            (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
            new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue)
            {
                ExecutionTimeout = TimeSpan.FromHours(1),
                Memo = new Dictionary<string, object> { ["memokey1"] = "memoval1" },
            });
        var schedule = new Schedule(
            Action: action,
            Spec: new()
            {
                Calendars = new List<ScheduleCalendarSpec>
                {
                    new()
                    {
                        Second = new List<ScheduleRange> { new(1) },
                        Minute = new List<ScheduleRange> { new(2, 3) },
                        Hour = new List<ScheduleRange> { new(4, 5, 6) },
                        DayOfMonth = new List<ScheduleRange> { new(7) },
                        Month = new List<ScheduleRange> { new(9) },
                        Year = new List<ScheduleRange> { new(2080) },
                        // Intentionally leave day of week absent to check default
                        Comment = "spec comment 1",
                    },
                },
                Intervals = new List<ScheduleIntervalSpec>
                {
                    new(Every: TimeSpan.FromDays(10), Offset: TimeSpan.FromDays(2)),
                },
                CronExpressions = new[] { "0 12 * * MON" },
                Skip = new List<ScheduleCalendarSpec>
                {
                    new() { Year = new List<ScheduleRange> { new(2050) } },
                },
                StartAt = new(2060, 7, 8, 9, 10, 11, DateTimeKind.Utc),
                Jitter = TimeSpan.FromSeconds(80),
            })
        {
            Policy = new()
            {
                Overlap = ScheduleOverlapPolicy.BufferOne,
                CatchupWindow = TimeSpan.FromMinutes(5),
                PauseOnFailure = true,
            },
            State = new()
            {
                Note = "sched note 1",
                Paused = true,
                RemainingActions = 30,
            },
        };
        var handle = await CreateScheduleAsync(
            $"schedule-{Guid.NewGuid()}",
            schedule,
            new() { Memo = new Dictionary<string, object> { ["memokey2"] = "memoval2" } });

        // Describe it and check values
        var desc = await handle.DescribeAsync();
        Assert.Equal(handle.Id, desc.Id);
        var descAction = Assert.IsType<ScheduleActionStartWorkflow>(desc.Schedule.Action);
        Assert.Equal(action.Workflow, descAction.Workflow);
        var descParams = await Assert.IsType<EncodedRawValue>(descAction.Args.Single()).ToValueAsync<KSWorkflowParams>();
        Assert.Equal(
            "some result",
            descParams.Actions?.Single()?.Result?.Value?.ToString());
        Assert.Equal(action.Options.ExecutionTimeout, descAction.Options.ExecutionTimeout);
        Assert.Null(descAction.Options.Priority);
        Assert.Equal(
            "memoval1",
            await Assert.IsType<EncodedRawValue>(descAction.Options.Memo!["memokey1"]).ToValueAsync<string>());
        Assert.Equal("memoval2", await desc.Memo["memokey2"].ToValueAsync<string>());
        AssertMore.EqualAsJson(
            schedule.Spec with
            {
                // Cron becomes calendar
                CronExpressions = Array.Empty<string>(),
                Calendars = new List<ScheduleCalendarSpec>
                {
                    schedule.Spec.Calendars.Single(),
                    new()
                    {
                        Second = new List<ScheduleRange> { new(0) },
                        Minute = new List<ScheduleRange> { new(0) },
                        Hour = new List<ScheduleRange> { new(12) },
                        DayOfMonth = new List<ScheduleRange> { new(1, 31) },
                        Month = new List<ScheduleRange> { new(1, 12) },
                        DayOfWeek = new List<ScheduleRange> { new(1) },
                    },
                },
            },
            desc.Schedule.Spec);
        AssertMore.EqualAsJson(schedule.Policy, desc.Schedule.Policy);
        AssertMore.EqualAsJson(schedule.State, desc.Schedule.State);

        // Update to just change the schedule workflow's task timeout
        await handle.UpdateAsync(input =>
        {
            var action = Assert.IsType<ScheduleActionStartWorkflow>(input.Description.Schedule.Action);
            action.Options.TaskTimeout = TimeSpan.FromMinutes(7);
            return new(input.Description.Schedule);
        });
        desc = await handle.DescribeAsync();
        descAction = Assert.IsType<ScheduleActionStartWorkflow>(desc.Schedule.Action);
        Assert.Equal(TimeSpan.FromMinutes(7), descAction.Options.TaskTimeout);

        // Update but cancel update
        var expectedUpdateTime = desc.Info.LastUpdatedAt!;
        await handle.UpdateAsync(_ => (ScheduleUpdate?)null);
        Assert.Equal(expectedUpdateTime, (await handle.DescribeAsync()).Info.LastUpdatedAt);

        // Update to only be a schedule of simple defaults
        var newSched = new Schedule(
            Action: action,
            Spec: new())
        { State = new() { Paused = true } };
        await handle.UpdateAsync(_ => new(newSched));
        desc = await handle.DescribeAsync();
        Assert.NotEqual(expectedUpdateTime, desc.Info.LastUpdatedAt);
        // Try to create a duplicate
        await Assert.ThrowsAsync<ScheduleAlreadyRunningException>(
            () => Client.CreateScheduleAsync(handle.Id, newSched));

        // Confirm paused
        Assert.True(desc.Schedule.State.Paused);
        // Pause and confirm still paused
        await handle.PauseAsync();
        desc = await handle.DescribeAsync();
        Assert.True(desc.Schedule.State.Paused);
        Assert.Equal("Paused via .NET SDK", desc.Schedule.State.Note);
        // Unpause
        await handle.UnpauseAsync();
        desc = await handle.DescribeAsync();
        Assert.False(desc.Schedule.State.Paused);
        Assert.Equal("Unpaused via .NET SDK", desc.Schedule.State.Note);
        // Pause with custom message
        await handle.PauseAsync("test1");
        desc = await handle.DescribeAsync();
        Assert.True(desc.Schedule.State.Paused);
        Assert.Equal("test1", desc.Schedule.State.Note);
        // Unpause with custom message
        await handle.UnpauseAsync("test2");
        desc = await handle.DescribeAsync();
        Assert.False(desc.Schedule.State.Paused);
        Assert.Equal("test2", desc.Schedule.State.Note);

        // Trigger
        Assert.Equal(0, desc.Info.NumActions);
        await handle.TriggerAsync();
        await AssertMore.EqualEventuallyAsync(1, async () =>
        {
            desc = await handle.DescribeAsync();
            return desc.Info.NumActions;
        });

        // Get workflow run and check its results
        var exec = Assert.IsType<ScheduleActionExecutionStartWorkflow>(desc.Info.RecentActions.Single().Action);
        Assert.Equal(
            "some result",
            await Client.GetWorkflowHandle(exec.WorkflowId, exec.FirstExecutionRunId).GetResultAsync<string>());

#if NETCOREAPP3_0_OR_GREATER
        // Create 4 more schedules of the same type and confirm they are in the list eventually.
        // But create two with different search attributes.
        await EnsureSearchAttributesPresentAsync();
        var optsWithAttrs = new ScheduleOptions()
        {
            TypedSearchAttributes = new SearchAttributeCollection.Builder().
                Set(AttrKeyword, "SomeKeyword").Set(AttrLong, 1234).ToSearchAttributeCollection(),
        };
        var handle1 = await CreateScheduleAsync($"{handle.Id}-1", newSched);
        var handle2 = await CreateScheduleAsync($"{handle.Id}-2", newSched);
        var handle3 = await CreateScheduleAsync($"{handle.Id}-3", newSched, optsWithAttrs);
        var handle4 = await CreateScheduleAsync($"{handle.Id}-4", newSched, optsWithAttrs);
        var expectedIds = new List<string> { handle.Id, handle1.Id, handle2.Id, handle3.Id, handle4.Id };
        await AssertMore.EqualEventuallyAsync(expectedIds, async () =>
        {
            var actualIds = new List<string>();
            await foreach (var sched in Client.ListSchedulesAsync())
            {
                if (expectedIds.Contains(sched.Id))
                {
                    actualIds.Add(sched.Id);
                }
            }
            actualIds.Sort();
            return actualIds;
        });

        // Confirm list with query works. A later query can still miss schedules that the last
        // list returned, so this one retries too.
        var actualIds = new List<string>();
        await AssertMore.EqualEventuallyAsync(new List<string> { handle3.Id, handle4.Id }, async () =>
        {
            actualIds = new List<string>();
            await foreach (var sched in Client.ListSchedulesAsync(
                               new() { Query = $"{AttrKeyword.Name} = 'SomeKeyword'" }))
            {
                actualIds.Add(sched.Id);
            }
            actualIds.Sort();
            return actualIds;
        });

        // Update the SAs of the 3rd schedule, wipe out the SAs of the 4th, confirm they
        // are no longer in the list with 'SomeKeyword'
        await handle3.UpdateAsync(input =>
        {
            var existing = input.Description.TypedSearchAttributes;
            return new(input.Description.Schedule)
            {
                TypedSearchAttributes = new SearchAttributeCollection.Builder(existing)
                    .Set(AttrKeyword, "Enchi")
                    .ToSearchAttributeCollection(),
            };
        });
        await handle4.UpdateAsync(input =>
        {
            return new(input.Description.Schedule)
            {
                TypedSearchAttributes = SearchAttributeCollection.Empty,
            };
        });
        await AssertMore.EqualEventuallyAsync(0, async () =>
        {
            actualIds = new List<string>();
            await foreach (var sched in Client.ListSchedulesAsync(
                               new() { Query = $"{AttrKeyword.Name} = 'SomeKeyword'" }))
            {
                actualIds.Add(sched.Id);
            }

            return actualIds.Count;
        });
        // Verify that 3 is still present and 4 is not with the long attribute
        await AssertMore.EqualEventuallyAsync(
            new List<string> { handle3.Id }, async () =>
        {
            actualIds = new List<string>();
            await foreach (var sched in Client.ListSchedulesAsync(
                               new() { Query = $"{AttrLong.Name} = 1234" }))
            {
                actualIds.Add(sched.Id);
            }
            return actualIds;
        });
        // Verify simply replacing in fact eliminates unincluded attributes
        await handle3.UpdateAsync(input =>
        {
            return new(input.Description.Schedule)
            {
                TypedSearchAttributes = new SearchAttributeCollection.Builder()
                    .Set(AttrKeyword, "AnotherThing")
                    .ToSearchAttributeCollection(),
            };
        });
        await AssertMore.EqualEventuallyAsync(0, async () =>
        {
            actualIds = new List<string>();
            await foreach (var sched in Client.ListSchedulesAsync(
                               new() { Query = $"{AttrLong.Name} = 1234" }))
            {
                actualIds.Add(sched.Id);
            }
            return actualIds.Count;
        });
#endif
    }

    [Fact]
    public async Task CreateScheduleAsync_Priority_RoundTrips()
    {
        var priority = new Priority(priorityKey: 2, fairnessKey: "tenant-a", fairnessWeight: 1.5f);
        var handle = await CreateScheduleAsync(
            $"schedule-{Guid.NewGuid()}",
            new(
                Action: ScheduleActionStartWorkflow.Create(
                    "SomeWorkflow",
                    Array.Empty<object?>(),
                    new(id: $"workflow-{Guid.NewGuid()}", taskQueue: $"tq-{Guid.NewGuid()}")
                    {
                        Priority = priority,
                    }),
                Spec: new())
            {
                State = new() { Paused = true },
            });
        var desc = await handle.DescribeAsync();
        Assert.Equal(
            priority,
            Assert.IsType<ScheduleActionStartWorkflow>(desc.Schedule.Action).Options.Priority);

        // An update that does not touch the priority must not drop it
        await handle.UpdateAsync(input =>
        {
            var action = Assert.IsType<ScheduleActionStartWorkflow>(input.Description.Schedule.Action);
            action.Options.TaskTimeout = TimeSpan.FromMinutes(7);
            return new(input.Description.Schedule);
        });
        desc = await handle.DescribeAsync();
        Assert.Equal(
            priority,
            Assert.IsType<ScheduleActionStartWorkflow>(desc.Schedule.Action).Options.Priority);

        var newPriority = new Priority(fairnessKey: "tenant-b");
        await handle.UpdateAsync(input =>
        {
            var action = Assert.IsType<ScheduleActionStartWorkflow>(input.Description.Schedule.Action);
            action.Options.Priority = newPriority;
            return new(input.Description.Schedule);
        });
        desc = await handle.DescribeAsync();
        Assert.Equal(
            newPriority,
            Assert.IsType<ScheduleActionStartWorkflow>(desc.Schedule.Action).Options.Priority);
    }

    [Fact]
    public async Task CreateScheduleAsync_VersioningOverride_RoundTrips()
    {
        var handle = await CreateScheduleAsync(
            $"schedule-{Guid.NewGuid()}",
            new(
                Action: ScheduleActionStartWorkflow.Create(
                    "SomeWorkflow",
                    Array.Empty<object?>(),
                    new(id: $"workflow-{Guid.NewGuid()}", taskQueue: $"tq-{Guid.NewGuid()}")
                    {
                        VersioningOverride = new VersioningOverride.AutoUpgrade(),
                    }),
                Spec: new())
            {
                State = new() { Paused = true },
            });
        var desc = await handle.DescribeAsync();
        var descAction = Assert.IsType<ScheduleActionStartWorkflow>(desc.Schedule.Action);
        Assert.Equal(new VersioningOverride.AutoUpgrade(), descAction.Options.VersioningOverride);
    }

    [Fact]
    public async Task CreateScheduleAsync_CalendarSpecDefaults_AreProper()
    {
        var arg = new KSWorkflowParams(new KSAction(Result: new("some result")));
        var handle = await CreateScheduleAsync(
            $"schedule-{Guid.NewGuid()}",
            new(
                Action: ScheduleActionStartWorkflow.Create(
                    (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
                    new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue)),
                Spec: new() { Calendars = new List<ScheduleCalendarSpec> { new() } })
            {
                State = new() { Paused = true },
            });
        var desc = await handle.DescribeAsync();
        AssertMore.EqualAsJson(new ScheduleCalendarSpec(), desc.Schedule.Spec.Calendars.Single());
        // Make sure that every next time has all zero time portion and is one day after the
        // previous
        Assert.Equal(10, desc.Info.NextActionTimes.Count);
        for (var i = 0; i < desc.Info.NextActionTimes.Count; i++)
        {
            var nextTime = desc.Info.NextActionTimes.ElementAt(i);
            Assert.Equal(0, nextTime.Second);
            Assert.Equal(0, nextTime.Minute);
            Assert.Equal(0, nextTime.Hour);
            if (i > 0)
            {
                Assert.Equal(
                    desc.Info.NextActionTimes.ElementAt(i - 1) + TimeSpan.FromDays(1),
                    nextTime);
            }
        }
    }

    [Fact]
    public async Task CreateScheduleAsync_TriggerImmediately_Succeeds()
    {
        // Create paused schedule that triggers immediately
        var arg = new KSWorkflowParams(new KSAction(Result: new("some result")));
        var handle = await CreateScheduleAsync(
            $"schedule-{Guid.NewGuid()}",
            new(
                Action: ScheduleActionStartWorkflow.Create(
                    (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
                    new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue)),
                Spec: new())
            {
                State = new() { Paused = true },
            },
            new() { TriggerImmediately = true });

        // Confirm workflow result. The schedule can take the triggered action after the create
        // call returns.
        var action = await AssertMore.EventuallyAsync(async () =>
        {
            var desc = await handle.DescribeAsync();
            Assert.Equal(1, desc.Info.NumActions);
            return Assert.Single(desc.Info.RecentActions).Action;
        });
        var exec = Assert.IsType<ScheduleActionExecutionStartWorkflow>(action);
        Assert.Equal(
            "some result",
            await Client.GetWorkflowHandle(exec.WorkflowId, exec.FirstExecutionRunId).GetResultAsync<string>());
    }

    [Fact]
    public async Task CreateScheduleAsync_Backfill_CreatesProperActions()
    {
        // Create paused schedule that runs every minute and has two backfills
        var now = DateTime.UtcNow;
        // Intervals align to the epoch boundary, so trim off seconds
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute));
        var arg = new KSWorkflowParams(new KSAction(Result: new("some result")));
        var handle = await CreateScheduleAsync(
            $"schedule-{Guid.NewGuid()}",
            new(
                Action: ScheduleActionStartWorkflow.Create(
                    (IKitchenSinkWorkflow wf) => wf.RunAsync(arg),
                    new(id: $"workflow-{Guid.NewGuid()}", taskQueue: Env.KitchenSinkWorkerTaskQueue)),
                Spec: new()
                {
                    Intervals = new List<ScheduleIntervalSpec> { new(Every: TimeSpan.FromMinutes(1)) },
                })
            {
                State = new() { Paused = true },
            },
            new()
            {
                // Backfill across 61 seconds starting 1s before minute boundary and confirm 2 count
                Backfills = new List<ScheduleBackfill>
                {
                    new(
                        StartAt: now - TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1),
                        EndAt: now - TimeSpan.FromMinutes(9),
                        Overlap: ScheduleOverlapPolicy.AllowAll),
                },
            });
        // The schedule can take backfill actions after the call returns.
        await AssertMore.EqualEventuallyAsync(2, async () => (await handle.DescribeAsync()).Info.NumActions);

        // These ranges must not share a minute boundary. An action in both ranges gets the same
        // workflow ID twice, and the server rejects the second start only while the first run is
        // still open, so the count would change with the speed of the worker. Each range starts
        // 1 second before a boundary because servers before 1.24 do not include the start time.
        await handle.BackfillAsync(new List<ScheduleBackfill>
        {
            new(
                StartAt: now - TimeSpan.FromMinutes(4) - TimeSpan.FromSeconds(1),
                EndAt: now - TimeSpan.FromMinutes(2),
                Overlap: ScheduleOverlapPolicy.AllowAll),
            new(
                StartAt: now - TimeSpan.FromMinutes(1) - TimeSpan.FromSeconds(1),
                EndAt: now,
                Overlap: ScheduleOverlapPolicy.AllowAll),
        });
        // 2 actions from the first backfill, 3 from the range that ends 2 minutes before now, and
        // 2 from the range that ends now
        await AssertMore.EqualEventuallyAsync(7, async () => (await handle.DescribeAsync()).Info.NumActions);
    }

    [Fact]
    public void FromProto_CatchupWindowUnspecified_Null()
    {
        var policy = SchedulePolicy.FromProto(new Temporalio.Api.Schedule.V1.SchedulePolicies());

        Assert.Null(policy.CatchupWindow);
    }

    [Fact]
    public void ToProto_CatchupWindowUnspecified_Omitted()
    {
        var proto = new SchedulePolicy().ToProto();

        Assert.Null(proto.CatchupWindow);
    }

    [Fact]
    public void ToProto_CatchupWindowExplicitZero_Serialized()
    {
        var proto = new SchedulePolicy { CatchupWindow = TimeSpan.Zero }.ToProto();

        Assert.Equal(Duration.FromTimeSpan(TimeSpan.Zero), proto.CatchupWindow);
    }

    private async Task<ScheduleHandle> CreateScheduleAsync(
        string id, Schedule schedule, ScheduleOptions? options = null)
    {
        var handle = await Client.CreateScheduleAsync(id, schedule, options);
        createdSchedules.Add(handle);
        return handle;
    }
}
