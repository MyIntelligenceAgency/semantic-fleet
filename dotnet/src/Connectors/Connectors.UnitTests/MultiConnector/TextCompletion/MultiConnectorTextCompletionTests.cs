// Copyright (c) MyIA. All rights reserved.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MyIA.SemanticKernel.Connectors.AI.MultiConnector;
using MyIA.SemanticKernel.Connectors.AI.MultiConnector.Analysis;
using MyIA.SemanticKernel.Connectors.AI.MultiConnector.ArithmeticMocks;
using MyIA.SemanticKernel.Connectors.AI.MultiConnector.PromptSettings;
using Xunit;
using Xunit.Abstractions;

namespace SemanticKernel.Connectors.UnitTests.MultiConnector.TextCompletion;

/// <summary>
/// Unit tests for <see cref="MultiTextCompletion"/> class.
/// </summary>
public sealed class MultiConnectorTextCompletionTests : MultiConnectorTestsBase
{
    public MultiConnectorTextCompletionTests(ITestOutputHelper output) : base(output)
    {
    }

    [Fact]
    public void CreateCompletionsShouldReturnCorrectCompletions()
    {
        var settings = new MultiTextCompletionSettings();
        var completions = this.CreateCompletions(settings, TimeSpan.FromMilliseconds(10), 0.02m, TimeSpan.FromMilliseconds(5), 0.01m, new CallRequestCostCreditor());
        Assert.Equal(5, completions.Count);
        Assert.Equal("Primary", completions.First().Name);
        var secondaryCompletion = completions.Skip(1).First();
        Assert.StartsWith("Secondary", secondaryCompletion.Name, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(ArithmeticOperation.Add, 5, 3, 8)]
    [InlineData(ArithmeticOperation.Subtract, 5, 3, 2)]
    public async Task ArithmeticCompletionServiceShouldPerformOperationCorrectlyAsync(ArithmeticOperation operation, int operand1, int operand2, int expectedResult)
    {
        // Arrange
        var settings = new MultiTextCompletionSettings();
        var operations = new List<ArithmeticOperation>() { operation };
        var service = new ArithmeticCompletionService(settings, operations, new ArithmeticEngine(), TimeSpan.Zero, 0m, null);
        var prompt = ArithmeticEngine.GeneratePrompt(operation, operand1, operand2);

        // Act
        var result = await service.CompleteAsync(prompt, new MultiCompletionRequestSettings());

        // Assert
        Assert.Equal(expectedResult.ToString(CultureInfo.InvariantCulture), result);
    }

    [Theory]
    [InlineData("Compute Add(5, 3)", ArithmeticOperation.Add, 5, 3)]
    [InlineData("Compute Subtract(8, 2)", ArithmeticOperation.Subtract, 8, 2)]
    public void ArithmeticEngineShouldParsePromptCorrectly(string prompt, ArithmeticOperation expectedOperation, int expectedOperand1, int expectedOperand2)
    {
        // Act
        var parsed = ArithmeticEngine.ParsePrompt(prompt);

        // Assert
        Assert.Equal(expectedOperation, parsed.operation);
        Assert.Equal(expectedOperand1, parsed.operand1);
        Assert.Equal(expectedOperand2, parsed.operand2);
    }

    [Fact]
    public async Task MultiCompletionUsesDefaultPrimaryAssignsCostAsync()
    {
        var creditor = new CallRequestCostCreditor();
        // Arrange
        var settings = new MultiTextCompletionSettings() { EnablePromptSampling = false, Creditor = creditor };
        decimal expectedCost = 0.02m;

        int operand1 = 8;
        int operand2 = 4;
        var completionJobs = this.CreateSampleJobs(new[] { ArithmeticOperation.Multiply }, operand1, operand2);

        // Act
        var completions = this.CreateCompletions(settings, TimeSpan.Zero, expectedCost, TimeSpan.Zero, 0m, null);
        var primaryCompletion = completions.First();

        var multiConnector = new MultiTextCompletion(settings, completions[0], CancellationToken.None, loggerFactory: this.TestOutputHelper, otherCompletions: completions.Skip(1).ToArray());

        var primaryResults = await RunPromptsAsync(completionJobs, multiConnector, completions[0].GetCost).ConfigureAwait(false);

        var effectiveCost = creditor.OngoingCost;

        // Assert
        Assert.Equal(expectedCost, primaryCompletion.CostPerRequest);

        Assert.Equal(1, primaryResults.Count);
        Assert.Equal((operand1 * operand2).ToString(CultureInfo.InvariantCulture), primaryResults.First().result);
        Assert.Equal(expectedCost, effectiveCost);
    }

    /// <summary>
    /// In this theory, we test that the multi-connector analysis is able to optimize the cost per request and duration of a multi-connector completion, with a primary connector capable of handling all 4 arithmetic operation, and secondary connectors only capable of performing 1 each. Depending on their respective performances in parameters and the respective weights of duration and cost in the analysis settings, the multi-connector analysis should be able to determine the best connector to account for the given preferences.
    /// </summary>
    [Theory]
    [InlineData(20, 0.02, 2, 0.01, 1, 1, 0.01, "Secondary")]
    [InlineData(20, 0.02, 2, 0.1, 1, 1, 0.02, "Primary")]
    [InlineData(20, 0.02, 2, 0.1, 1, 0, 0.1, "Secondary")]
    public async Task MultiConnectorAnalysisShouldDecreaseCostsAsync(int primaryDuration = 2, decimal primaryCost = 0.02m, int secondaryDuration = 1,
        decimal secondaryCost = 0.01m,
        double durationWeight = 1,
        double costWeight = 1,
        decimal expectedCost = 0.01m,
        string expectedConnector = "Secondary")
    {
        //Arrange

        //We configure settings to enable analysis, and let the connector discover the best settings, updating on the fly and deleting analysis file 
        var settings = new MultiTextCompletionSettings()
        {
            AnalysisSettings = new MultiCompletionAnalysisSettings()
            {
                EnableAnalysis = true,
                NbPromptTests = 1,
                AnalysisAwaitsManualTrigger = true,
                AnalysisDelay = TimeSpan.Zero,
                TestsPeriod = TimeSpan.Zero,
                EvaluationPeriod = TimeSpan.Zero,
                SuggestionPeriod = TimeSpan.Zero,
                UpdateSuggestedSettings = true,
                //Uncomment the following lines for additional debugging information
                DeleteAnalysisFile = false,
                SaveSuggestedSettings = true
            },
            PromptTruncationLength = 11,
            ConnectorComparer = MultiTextCompletionSettings.GetWeightedConnectorComparer(durationWeight, costWeight),
            // Uncomment to enable additional logging of MultiTextCompletion calls, results and/or test sample collection
            LogCallResult = true,
            LogTestCollection = true,
        };

        // Cleanup in case the previous test failed to delete the analysis file
        if (File.Exists(settings.AnalysisSettings.AnalysisFilePath))
        {
            File.Delete(settings.AnalysisSettings.AnalysisFilePath);

            this.TestOutputHelper.LogTrace("Deleted preexisting analysis file: {0}", settings.AnalysisSettings.AnalysisFilePath);
        }

        // We configure a primary completion with default performances and cost, secondary completion have a gain of 2 in performances and in cost, but they can only handle a single operation each

        var creditor = new CallRequestCostCreditor();

        var completions = this.CreateCompletions(settings, TimeSpan.FromMilliseconds(primaryDuration), primaryCost, TimeSpan.FromMilliseconds(secondaryDuration), secondaryCost, creditor);

        var completionJobs = this.CreateSampleJobs(Enum.GetValues(typeof(ArithmeticOperation)).Cast<ArithmeticOperation>().ToArray(), 8, 2);

        var multiConnector = new MultiTextCompletion(settings, completions[0], this.CleanupToken.Token, loggerFactory: this.TestOutputHelper, otherCompletions: completions.Skip(1).ToArray());

        // Create a task completion source to signal the completion of the optimization
        var optimizationCompletedTaskSource = new TaskCompletionSource<SuggestionCompletedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The collection of the samples is asynchronous: the prompts of the burst are sampled in one or
        // several batches, and the analysis raises one suggestion per run, a run covering only the
        // batches queued when it starts. The optimization is complete once every prompt type of the
        // test has been vetted, whichever run vetted it (semantic-fleet #123).
        var collectedPrompts = new HashSet<string>();
        var collectionCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        settings.AnalysisSettings.SamplesReceived += (sender, args) =>
        {
            lock (collectedPrompts)
            {
                foreach (var sample in args.NewSamples)
                {
                    collectedPrompts.Add(sample.Prompt);
                }

                if (collectedPrompts.Count >= completionJobs.Length)
                {
                    collectionCompleted.TrySetResult(true);
                }
            }
        };

        // Subscribe to the OptimizationCompleted event
        settings.AnalysisSettings.SuggestionCompleted += (sender, args) =>
        {
            // Signal the completion of the optimization, once every prompt type has been vetted
            if (AllPromptTypesVetted(args.SuggestedSettings, completionJobs))
            {
                optimizationCompletedTaskSource.TrySetResult(args);
            }
        };

        // Subscribe to the OptimizationCompleted event
        settings.AnalysisSettings.AnalysisTaskCrashed += (sender, args) =>
        {
            // Signal the completion of the optimization
            optimizationCompletedTaskSource.TrySetException(args.CrashEvent.Exception);
        };

        //Act

        settings.EnablePromptSampling = true;

        var primaryResults = await RunPromptsAsync(completionJobs, multiConnector, completions[0].GetCost).ConfigureAwait(false);

        var firstPassEffectiveCost = creditor.OngoingCost;
        decimal firstPassExpectedCost = primaryResults.Sum(tuple => tuple.expectedCost);

        // We disable prompt sampling to ensure no other tests are generated
        settings.EnablePromptSampling = false;

        // The collection stage is over once every prompt of the burst has been sampled
        await collectionCompleted.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

        // release optimization task
        settings.AnalysisSettings.AnalysisAwaitsManualTrigger = false;

        // The analysis registers its wait on its own thread: a release arriving before that registration
        // is lost, so the release is repeated until the suggestion arrives (same discipline as
        // MultiConnectorTelemetryTests).
        var releaseDeadline = DateTime.UtcNow.AddSeconds(30);
        while (!optimizationCompletedTaskSource.Task.IsCompleted && DateTime.UtcNow < releaseDeadline)
        {
            settings.AnalysisSettings.ReleaseAnalysisTasks();
            await Task.Delay(50).ConfigureAwait(false);
        }

        // Get the optimization results
        var optimizationResults = await optimizationCompletedTaskSource.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

        creditor.Reset();

        // Redo the same requests with the new settings
        var secondaryResults = await RunPromptsAsync(completionJobs, multiConnector, (s, s1) => expectedCost).ConfigureAwait(false);
        decimal secondPassExpectedCost = secondaryResults.Sum(tuple => tuple.expectedCost);
        var secondPassEffectiveCost = creditor.OngoingCost;

        // Assert

        for (int index = 0; index < completionJobs.Length; index++)
        {
            string? prompt = completionJobs[index].Prompt;
            var parsed = ArithmeticEngine.ParsePrompt(prompt);
            var realResult = ArithmeticEngine.Compute(parsed.operation, parsed.operand1, parsed.operand2).ToString(CultureInfo.InvariantCulture);
            Assert.Equal(realResult, primaryResults[index].result);
            Assert.Equal(realResult, secondaryResults[index].result);
        }

        Assert.Equal(firstPassExpectedCost, firstPassEffectiveCost);

        Assert.Equal(secondPassExpectedCost, secondPassEffectiveCost);

        // The chosen connector per prompt is derived deterministically from the analysis's
        // suggested settings through the production routing, never from wall-clock (which
        // depends on machine load and flaked on Windows CI). Only the identity of the
        // connector selected by the weighted comparer is asserted; the arithmetic and cost
        // assertions above are kept unchanged.
        for (int index = 0; index < completionJobs.Length; index++)
        {
            var promptSettings = optimizationResults.SuggestedSettings.GetPromptSettings(completionJobs[index], out _);
            var chosen = promptSettings.SelectAppropriateTextCompletion(completionJobs[index], completions, optimizationResults.SuggestedSettings.ConnectorComparer);
            var operation = ArithmeticEngine.ParsePrompt(completionJobs[index].Prompt).operation;
            var expectedName = expectedConnector == "Primary" ? "Primary" : $"Secondary - {operation}";
            Assert.Equal(expectedName, chosen.namedTextCompletion.Name);
        }
    }

    /// <summary>
    /// Determines whether the analysis has vetted the specialized secondary connector of every prompt of the theory.
    /// </summary>
    private static bool AllPromptTypesVetted(MultiTextCompletionSettings suggestedSettings, CompletionJob[] completionJobs)
    {
        foreach (var completionJob in completionJobs)
        {
            var promptSettings = suggestedSettings.GetPromptSettings(completionJob, out _);
            var operation = ArithmeticEngine.ParsePrompt(completionJob.Prompt).operation;
            if (!promptSettings.ConnectorSettingsDictionary.TryGetValue($"Secondary - {operation}", out PromptConnectorSettings? connectorSettings)
                || connectorSettings.VettingLevel <= VettingLevel.None)
            {
                return false;
            }
        }

        return true;
    }
}
