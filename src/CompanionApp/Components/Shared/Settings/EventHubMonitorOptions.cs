using Microsoft.Extensions.Configuration;

namespace CompanionApp.Components.Shared;

/// <summary>
/// Strongly typed Event Hub monitor settings, bound from the <c>CompanionApp:EventHubMonitor</c>
/// configuration section. These are shared/server-wide values and are configured only in
/// appsettings.json (no UI). Property initializers act as the defaults when a key is absent.
/// </summary>
public sealed class EventHubMonitorOptions
{
    /// <summary>Configuration section these options bind from.</summary>
    public const string SectionName = CompanionAppOptions.SectionName + ":EventHubMonitor";

    /// <summary>Controls whether the hosted reader should connect to the live Event Hub.</summary>
    [ConfigurationKeyName("eventhub_enabled")]
    public bool EventHubEnabled { get; set; } = true;

    /// <summary>Optional path to a newline-delimited JSON event file loaded at startup.</summary>
    public string LocalFilePath { get; set; } = string.Empty;

    /// <summary>Event Hub namespace connection string used by the server-side reader.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Event Hub (topic) name to consume.</summary>
    public string EventHubName { get; set; } = string.Empty;

    /// <summary>Optional Event Hub namespace used with managed identity authentication.</summary>
    public string EventHubNamespace { get; set; } = string.Empty;

    /// <summary>Consumer group to read from.</summary>
    public string ConsumerGroup { get; set; } = "$Default";

    /// <summary>Optional blob storage connection string for checkpointing.</summary>
    public string CheckpointStorage { get; set; } = string.Empty;

    /// <summary>Start position for a new consumer: "latest" or "earliest".</summary>
    public string StartPosition { get; set; } = "latest";

    /// <summary>Server-wide observability publication interval in seconds; circuits subscribe to publications.</summary>
    public int RefreshSeconds { get; set; } = 5;

    /// <summary>
    /// Hours that individual requests stay in memory for EventHub Monitor and Insights, counted from when CompanionApp
    /// received them. Values below 1 use 1.
    /// </summary>
    public int RequestRetentionHours { get; set; } = 1;

    /// <summary>
    /// Most requests kept in memory; when the cap is reached the oldest are dropped first. Values below 1 use the default.
    /// </summary>
    public int MaxRetainedRequests { get; set; } = DefaultMaxRetainedRequests;

    /// <summary>Default for <see cref="MaxRetainedRequests"/>.</summary>
    public const int DefaultMaxRetainedRequests = 20_000;
}
