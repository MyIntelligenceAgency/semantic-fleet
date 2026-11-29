// Copyright (c) MyIA. All rights reserved.

using System.Diagnostics;

namespace MyIA.SemanticKernel.Connectors.AI.MultiConnector.Diagnostics;

/// <summary>
/// Telemetry instrumentation of the multi-connector.
/// The connector exposes two <see cref="ActivitySource"/> instances, one per stage of the double queue:
/// sample collection (hot path, level 1 coalescence by accumulation) and analysis (level 2 coalescence by replacement).
/// Listening to both sources therefore shows, for a given producer burst, the collect span that closes on the
/// accumulated batch and the analysis span that collapses the coalesced triggers into a single run.
/// </summary>
public static class MultiConnectorDiagnostics
{
    /// <summary>
    /// The name of the <see cref="ActivitySource"/> carrying the sample collection stage.
    /// </summary>
    public const string CollectSourceName = "MyIA.SemanticKernel.Connectors.AI.MultiConnector.Collect";

    /// <summary>
    /// The name of the <see cref="ActivitySource"/> carrying the analysis stage and its per-call children.
    /// </summary>
    public const string AnalyzeSourceName = "MyIA.SemanticKernel.Connectors.AI.MultiConnector.Analyze";

    /// <summary>
    /// The activity name of the sample collection span. One span per collected series.
    /// </summary>
    public const string CollectSamplesActivityName = "collect.samples";

    /// <summary>
    /// The activity name of the analysis span. One span per analysis run, nested under the collection span that produced it.
    /// </summary>
    public const string AnalyzeSamplesActivityName = "analyze.samples";

    /// <summary>
    /// The activity name of a connector test call (a candidate connector answering a collected prompt).
    /// </summary>
    public const string TestConnectorActivityName = "test.connector";

    /// <summary>
    /// The activity name of a connector evaluation call (the vetting connector judging a test result).
    /// </summary>
    public const string EvaluateConnectorActivityName = "evaluate.connector";

    /// <summary>
    /// The number of connector tests accumulated in the collected series.
    /// </summary>
    public const string BatchSizeTag = "myia.multiconnector.batch.size";

    /// <summary>
    /// The number of pending analysis triggers collapsed into a single analysis run.
    /// </summary>
    public const string CoalescedJobsTag = "myia.multiconnector.coalesced.jobs";

    /// <summary>
    /// Whether the collected series was forwarded to the analysis stage.
    /// </summary>
    public const string JobForwardedTag = "myia.multiconnector.job.forwarded";

    /// <summary>
    /// The name of the connector serving the call or the test.
    /// </summary>
    public const string ConnectorNameTag = "myia.multiconnector.connector.name";

    /// <summary>
    /// The model identifier requested by the call settings, when one is set.
    /// </summary>
    public const string ModelNameTag = "myia.multiconnector.model.name";

    /// <summary>
    /// The name of the connector whose test result is being evaluated.
    /// </summary>
    public const string CandidateNameTag = "myia.multiconnector.candidate.name";

    /// <summary>
    /// The verdict returned by the vetting connector.
    /// </summary>
    public const string VettingVerdictTag = "myia.multiconnector.vetting.verdict";

    /// <summary>
    /// The verdict for a test result the vetting connector approved.
    /// </summary>
    public const string VettedVerdict = "vetted";

    /// <summary>
    /// The verdict for a test result the vetting connector rejected.
    /// </summary>
    public const string RejectedVerdict = "rejected";

    /// <summary>
    /// The verdict for a vetting answer that is neither true nor false and is therefore treated as rejected.
    /// </summary>
    public const string UnparseableVerdict = "unparseable";

    /// <summary>
    /// The source carrying the sample collection stage.
    /// </summary>
    public static readonly ActivitySource CollectSource = new(CollectSourceName);

    /// <summary>
    /// The source carrying the analysis stage and its per-call children.
    /// </summary>
    public static readonly ActivitySource AnalyzeSource = new(AnalyzeSourceName);

    /// <summary>
    /// Gets the ambient activity when, and only when, it belongs to the analysis source.
    /// The analysis pipeline is entered from the analysis span, but a caller may run vetting under an unrelated
    /// ambient activity (for instance a public validate call inside a host request): tagging through
    /// <see cref="Activity.Current"/> therefore has to be restricted to our own source, a foreign activity is never tagged.
    /// </summary>
    /// <returns>The current analysis activity, or null.</returns>
    internal static Activity? CurrentAnalyzeActivity()
    {
        var activity = Activity.Current;

        return activity is not null && ReferenceEquals(activity.Source, AnalyzeSource) ? activity : null;
    }
}
