// Copyright (c) MyIA. All rights reserved.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyIA.SemanticKernel.Connectors.AI.MultiConnector;
using MyIA.SemanticKernel.Connectors.AI.MultiConnector.Analysis;
using MyIA.SemanticKernel.Connectors.AI.MultiConnector.ArithmeticMocks;
using MyIA.SemanticKernel.Connectors.AI.MultiConnector.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace SemanticKernel.Connectors.UnitTests.MultiConnector.TextCompletion;

/// <summary>
/// Tests of the telemetry exposed by the multi-connector: one activity source per stage of its double queue,
/// each analysis run nested under the collection span that triggered it, and one child span per connector call.
/// The activity sources are shared by every connector of a test run, and the other test classes run in parallel:
/// each test tells its own spans apart by a marker of its own, and never counts the spans of the others.
/// </summary>
public sealed class MultiConnectorTelemetryTests : MultiConnectorTestsBase
{
    private const string TagPrefix = "myia.multiconnector.";

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan s_manualTriggerHold = TimeSpan.FromMilliseconds(300);

    public MultiConnectorTelemetryTests(ITestOutputHelper output) : base(output)
    {
    }

    /// <summary>
    /// A burst of prompts closes one collection span per accumulated batch, every analysis run is a single span
    /// nested under the collection span of its trigger, and the connector calls of a run are its children.
    /// </summary>
    [Fact]
    public async Task AnalysisRunsAreSpansNestedUnderCollectionSpansAsync()
    {
        using var recorder = new TelemetryRecorder();
        using var paths = new AnalysisTempPaths();
        var analysisSettings = CreateAnalysisSettings(paths, manualTrigger: true);
        var settings = new MultiTextCompletionSettings()
        {
            AnalysisSettings = analysisSettings,
            PromptTruncationLength = 11,
            ConnectorComparer = MultiTextCompletionSettings.GetWeightedConnectorComparer(1, 1),
        };

        var completions = this.CreateCompletions(settings, TimeSpan.FromMilliseconds(20), 0.02m, TimeSpan.FromMilliseconds(2), 0.01m, null);

        // The model name is unique to this run: it is the marker of the collection spans of this connector.
        var modelName = $"telemetry-model-{Guid.NewGuid():N}";
        var requestSettings = new MultiCompletionRequestSettings()
        {
            TemperatureMulti = 0,
            MaxTokensMulti = 10,
            ModelId = modelName
        };
        var completionJobs = new[] { ArithmeticOperation.Add, ArithmeticOperation.Subtract, ArithmeticOperation.Multiply, ArithmeticOperation.Divide }
            .Select(operation => new CompletionJob(ArithmeticEngine.GeneratePrompt(operation, 8, 2), requestSettings))
            .ToArray();

        // No logger factory on purpose: telemetry does not depend on logging, and the connector logs from parallel tasks.
        var multiConnector = new MultiTextCompletion(settings, completions[0], this.CleanupToken.Token, loggerFactory: null, otherCompletions: completions.Skip(1).ToArray());

        // Act: a burst of new prompts, each one sampled, while the analysis stage waits for its manual trigger.
        settings.EnablePromptSampling = true;
        await RunPromptsAsync(completionJobs, multiConnector, completions[0].GetCost).ConfigureAwait(false);
        settings.EnablePromptSampling = false;

        // Every prompt of the burst is new, so each one is sampled: the collection stage is over once the batches sum up.
        await WaitUntilAsync(() => SumTag(recorder.CollectSpans(modelName), MultiConnectorDiagnostics.BatchSizeTag) >= completionJobs.Length).ConfigureAwait(false);

        var collectSpans = recorder.CollectSpans(modelName);
        var forwardedSpans = collectSpans.Where(span => span.GetTagItem(MultiConnectorDiagnostics.JobForwardedTag) is true).ToList();
        Assert.NotEmpty(forwardedSpans);

        // The manual trigger is held: the analysis stage stays idle, and its wait is not analysis work.
        var holdStartTime = DateTime.UtcNow;
        await Task.Delay(s_manualTriggerHold).ConfigureAwait(false);

        analysisSettings.AnalysisAwaitsManualTrigger = false;

        // The analysis stage registers its wait on its own thread: a release arriving first would be lost,
        // so the release is repeated until a run starts.
        await WaitUntilAsync(() =>
        {
            analysisSettings.ReleaseAnalysisTasks();
            return recorder.AnalyzeSpans(collectSpans).Count > 0;
        }).ConfigureAwait(false);

        // The analysis stage ran the forwarded triggers to completion: one run span per drained set of triggers.
        await WaitUntilAsync(() =>
        {
            var ownAnalyzeSpans = recorder.AnalyzeSpans(collectSpans);
            return ownAnalyzeSpans.All(recorder.IsStopped)
                   && SumTag(ownAnalyzeSpans, MultiConnectorDiagnostics.CoalescedJobsTag) == forwardedSpans.Count;
        }).ConfigureAwait(false);

        // Assert: the collection stage closed one span per accumulated batch.
        Assert.Equal(completionJobs.Length, SumTag(collectSpans, MultiConnectorDiagnostics.BatchSizeTag));
        Assert.All(collectSpans, span => Assert.Equal("Primary", AssertTag<string>(span, MultiConnectorDiagnostics.ConnectorNameTag)));
        Assert.All(collectSpans, span => Assert.Equal(modelName, AssertTag<string>(span, MultiConnectorDiagnostics.ModelNameTag)));
        Assert.All(collectSpans, span => AssertTag<bool>(span, MultiConnectorDiagnostics.JobForwardedTag));

        // The analysis stage ran the forwarded triggers as spans nested under their collection span, and none started during the hold.
        var analyzeSpans = recorder.AnalyzeSpans(collectSpans);

        Assert.NotEmpty(analyzeSpans);
        Assert.All(analyzeSpans, span => Assert.Contains(collectSpans, collectSpan => collectSpan.Id == span.ParentId));
        Assert.All(analyzeSpans, span => Assert.True(span.StartTimeUtc >= holdStartTime.Add(s_manualTriggerHold * 0.8)));

        // The analysis file is written by the collection stage, whichever batch was forwarded: the runs it started from
        // hold every sampled prompt once in total.
        Assert.Equal(completionJobs.Length, SumTag(analyzeSpans, MultiConnectorDiagnostics.BatchSizeTag));

        // Each connector call of a run is a child span of that run.
        var runChildren = recorder.ChildrenOf(analyzeSpans);
        var testSpans = runChildren.Where(span => span.OperationName == MultiConnectorDiagnostics.TestConnectorActivityName).ToList();
        var evaluateSpans = runChildren.Where(span => span.OperationName == MultiConnectorDiagnostics.EvaluateConnectorActivityName).ToList();

        Assert.NotEmpty(testSpans);
        Assert.NotEmpty(evaluateSpans);
        Assert.Contains(testSpans, span => AssertTag<string>(span, MultiConnectorDiagnostics.ConnectorNameTag) == "Primary");
        Assert.Contains(testSpans, span => AssertTag<string>(span, MultiConnectorDiagnostics.ConnectorNameTag).StartsWith("Secondary", StringComparison.Ordinal));
        Assert.All(evaluateSpans, span => Assert.Equal("Primary", AssertTag<string>(span, MultiConnectorDiagnostics.ConnectorNameTag)));
        Assert.All(evaluateSpans, span => Assert.Contains(AssertTag<string>(span, MultiConnectorDiagnostics.CandidateNameTag), completions.Select(completion => completion.Name)));
        Assert.All(evaluateSpans, span => Assert.Contains(AssertTag<string>(span, MultiConnectorDiagnostics.VettingVerdictTag),
            new[] { MultiConnectorDiagnostics.VettedVerdict, MultiConnectorDiagnostics.RejectedVerdict, MultiConnectorDiagnostics.UnparseableVerdict }));

        // Every tag belongs to the connector namespace: names, counts and verdicts, never prompt or result text.
        Assert.All(collectSpans.Concat(analyzeSpans).Concat(testSpans).Concat(evaluateSpans),
            span => Assert.All(span.Tags, tag => Assert.StartsWith(TagPrefix, tag.Key, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Triggers that arrive while the analysis stage debounces on the first one are collapsed into a single analysis run.
    /// </summary>
    [Fact]
    public async Task PendingTriggersCollapseIntoOneAnalysisRunAsync()
    {
        using var recorder = new TelemetryRecorder();
        using var paths = new AnalysisTempPaths();
        var analysisSettings = CreateAnalysisSettings(paths, manualTrigger: false);
        analysisSettings.AnalysisDelay = TimeSpan.FromMilliseconds(500);

        var settings = new MultiTextCompletionSettings() { AnalysisSettings = analysisSettings };
        var completions = this.CreateCompletions(settings, TimeSpan.Zero, 0m, TimeSpan.Zero, 0m, null);

        // The parent activity is the marker of the analysis spans triggered here: the jobs carry its context.
        using var triggerParent = new Activity("test.trigger");
        triggerParent.Start();

        try
        {
            // Act: one trigger, then the next ones while the analysis stage waits the delay of the first.
            const int pendingTriggers = 5;

            AnalysisJob CreateJob()
            {
                return new AnalysisJob(settings, completions, null, this.CleanupToken.Token) { ParentActivityContext = triggerParent.Context };
            }

            await analysisSettings.AddAnalysisJobAsync(CreateJob()).ConfigureAwait(false);

            for (var i = 1; i < pendingTriggers; i++)
            {
                await analysisSettings.AddAnalysisJobAsync(CreateJob()).ConfigureAwait(false);
            }

            await WaitUntilAsync(() => recorder.ChildrenOf(new[] { triggerParent }).Any(recorder.IsStopped)).ConfigureAwait(false);

            // Assert
            var analyzeSpan = recorder.ChildrenOf(new[] { triggerParent }).Single();
            Assert.Equal(pendingTriggers, AssertTag<int>(analyzeSpan, MultiConnectorDiagnostics.CoalescedJobsTag));
        }
        finally
        {
            analysisSettings.StopAnalysisTask();
        }
    }

    /// <summary>
    /// A vetting call made outside an analysis run nests under the activity of its caller, and that caller activity
    /// is never tagged with multi-connector tags.
    /// </summary>
    [Fact]
    public async Task VettingCallOutsideAnalysisNestsUnderCallerActivityAndLeavesItUntaggedAsync()
    {
        using var recorder = new TelemetryRecorder();
        using var paths = new AnalysisTempPaths();
        var analysisSettings = CreateAnalysisSettings(paths, manualTrigger: false);

        var settings = new MultiTextCompletionSettings() { AnalysisSettings = analysisSettings };
        var completions = this.CreateCompletions(settings, TimeSpan.Zero, 0m, TimeSpan.Zero, 0m, null);
        var analysisJob = new AnalysisJob(settings, completions, null, this.CleanupToken.Token);

        var candidate = completions[1];
        var candidateTest = ConnectorTest.Create(
            new CompletionJob(ArithmeticEngine.GeneratePrompt(ArithmeticOperation.Add, 8, 2), new MultiCompletionRequestSettings() { TemperatureMulti = 0, MaxTokensMulti = 10 }),
            candidate,
            "10",
            TimeSpan.Zero,
            0m);

        // Act: the evaluation runs under the activity of an unrelated host request.
        using var hostActivity = new Activity("host.request");
        hostActivity.Start();

        var evaluation = await analysisSettings.EvaluateConnectorTestAsync(candidateTest, analysisJob).ConfigureAwait(false);

        // Assert
        Assert.NotNull(evaluation);
        Assert.True(evaluation.IsVetted);

        var evaluateSpan = recorder.SpansNamed(MultiConnectorDiagnostics.EvaluateConnectorActivityName).Single(span => span.ParentId == hostActivity.Id);

        Assert.Equal("Primary", AssertTag<string>(evaluateSpan, MultiConnectorDiagnostics.ConnectorNameTag));
        Assert.Equal(candidate.Name, AssertTag<string>(evaluateSpan, MultiConnectorDiagnostics.CandidateNameTag));
        Assert.Equal(MultiConnectorDiagnostics.VettedVerdict, AssertTag<string>(evaluateSpan, MultiConnectorDiagnostics.VettingVerdictTag));

        Assert.DoesNotContain(hostActivity.Tags, tag => tag.Key.StartsWith(TagPrefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Builds analysis settings that leave no file behind and share none with the other test classes, which run in parallel.
    /// </summary>
    private static MultiCompletionAnalysisSettings CreateAnalysisSettings(AnalysisTempPaths paths, bool manualTrigger)
    {
        return new MultiCompletionAnalysisSettings()
        {
            EnableAnalysis = true,
            NbPromptTests = 1,
            AnalysisAwaitsManualTrigger = manualTrigger,
            AnalysisDelay = TimeSpan.Zero,
            TestsPeriod = TimeSpan.Zero,
            EvaluationPeriod = TimeSpan.Zero,
            SuggestionPeriod = TimeSpan.Zero,
            UpdateSuggestedSettings = true,
            SaveSuggestedSettings = false,
            DeleteAnalysisFile = true,
            AnalysisFilePath = paths.AnalysisFilePath,
            MultiCompletionSettingsFilePath = paths.SettingsFilePath
        };
    }

    private static int SumTag(IEnumerable<Activity> spans, string key)
    {
        return spans.Sum(span => span.GetTagItem(key) is int value ? value : 0);
    }

    private static T AssertTag<T>(Activity span, string key)
    {
        var value = span.GetTagItem(key);
        Assert.True(value is T, $"Tag {key} is missing or not of type {typeof(T).Name} on span {span.OperationName}.");
        return (T)value!;
    }

    /// <summary>
    /// Polls the condition at a short interval, and fails the test if it does not hold within the timeout.
    /// </summary>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(timer.Elapsed < s_timeout, "Condition not met within the timeout.");
            await Task.Delay(TimeSpan.FromMilliseconds(20)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Records every activity emitted by the two multi-connector sources, whoever the connector that emitted it.
    /// </summary>
    private sealed class TelemetryRecorder : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly ConcurrentDictionary<Activity, byte> _stopped = new();

        public ConcurrentBag<Activity> Started { get; } = new();

        public TelemetryRecorder()
        {
            this._listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == MultiConnectorDiagnostics.CollectSourceName || source.Name == MultiConnectorDiagnostics.AnalyzeSourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStarted = activity => this.Started.Add(activity),
                ActivityStopped = activity => this._stopped.TryAdd(activity, 0)
            };

            ActivitySource.AddActivityListener(this._listener);
        }

        /// <summary>
        /// The collection spans of the connector whose requests carry the given model name.
        /// </summary>
        public List<Activity> CollectSpans(string modelName)
        {
            return this.SpansNamed(MultiConnectorDiagnostics.CollectSamplesActivityName)
                .Where(activity => (activity.GetTagItem(MultiConnectorDiagnostics.ModelNameTag) as string) == modelName)
                .ToList();
        }

        /// <summary>
        /// The analysis runs triggered by the given collection spans.
        /// </summary>
        public List<Activity> AnalyzeSpans(IReadOnlyCollection<Activity> collectSpans)
        {
            return this.ChildrenOf(collectSpans).Where(activity => activity.OperationName == MultiConnectorDiagnostics.AnalyzeSamplesActivityName).ToList();
        }

        /// <summary>
        /// Every recorded span whose direct parent is one of the given activities.
        /// </summary>
        public List<Activity> ChildrenOf(IReadOnlyCollection<Activity> parents)
        {
            var parentIds = parents.Select(parent => parent.Id).ToHashSet(StringComparer.Ordinal);

            return this.Started.Where(activity => activity.ParentId != null && parentIds.Contains(activity.ParentId)).ToList();
        }

        public List<Activity> SpansNamed(string operationName)
        {
            return this.Started.Where(activity => activity.OperationName == operationName).ToList();
        }

        public bool IsStopped(Activity activity)
        {
            return this._stopped.ContainsKey(activity);
        }

        public void Dispose()
        {
            this._listener.Dispose();
        }
    }

    /// <summary>
    /// Unique analysis file paths, deleted on disposal.
    /// </summary>
    private sealed class AnalysisTempPaths : IDisposable
    {
        public string AnalysisFilePath { get; } = Path.Combine(Path.GetTempPath(), $"MultiTextCompletion-telemetry-analysis-{Guid.NewGuid():N}.json");

        public string SettingsFilePath { get; } = Path.Combine(Path.GetTempPath(), $"MultiTextCompletion-telemetry-settings-{Guid.NewGuid():N}.json");

        public void Dispose()
        {
            foreach (var path in new[] { this.AnalysisFilePath, this.SettingsFilePath })
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
    }
}
