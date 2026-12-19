// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.AppBackups;

/// <summary>Domain-specific operations carried by the scoped EntityHub feed.</summary>
public static class OperationalRealtimeEvents
{
    public const string BackupChanged = "BackupChanged";

    /// <summary>A monitored application of the project (the event id) stored new OTLP logs or errors.</summary>
    public const string AppTelemetryChanged = "AppTelemetryChanged";

    /// <summary>O-20: new log lines of a task of the server (the event id, carried on the Server feed) were stored,
    /// a task still running included.</summary>
    public const string ServerLogsChanged = "ServerLogsChanged";

    /// <summary>O-20: new log lines of a pipeline task of the project (the event id, carried on the Project feed) were
    /// stored, or a run of the project ended.</summary>
    public const string ProjectLogsChanged = "ProjectLogsChanged";

    /// <summary>O-20: the host quality evaluation of the server (the event id, carried on the Server feed) was stored.</summary>
    public const string ServerHostQualityChanged = "ServerHostQualityChanged";

    /// <summary>O-20: a work item of the project (the event id, carried on the Project feed) was created, changed,
    /// moved or deleted.</summary>
    public const string WorkItemsChanged = "WorkItemsChanged";
}
