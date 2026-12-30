// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;

namespace Aetheus.Agent.Core.Services;

/// <summary>File-backed <see cref="IRebootOccurrenceJournal"/> in the agent work directory. The occurrence is the one the order
/// carries, compared with itself alone: no clock is read. A damaged record is deleted once it was reported unreadable, so it
/// costs one night and not every one after it.</summary>
internal sealed class RebootOccurrenceJournal(
    IOptions<AetheusAgentOptions> options, Func<string?> readBootId, ILogger<RebootOccurrenceJournal> logger) : IRebootOccurrenceJournal
{
    internal const string FileName = ".agent-last-reboot.json";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _workDirectory = options.Value.WorkDirectory;

    internal string RecordPath => Path.Combine(_workDirectory, FileName);

    private sealed record RebootRecord(DateTime OccurrenceUtc, string? BootId);

    public RebootOccurrenceState Read(DateTime occurrenceUtc)
    {
        try
        {
            if (!File.Exists(RecordPath)) return RebootOccurrenceState.NotRun;
            if (JsonSerializer.Deserialize<RebootRecord>(File.ReadAllText(RecordPath), JsonOptions) is not { } last)
                throw new JsonException("The record is empty.");
            if (last.OccurrenceUtc.ToUniversalTime() != occurrenceUtc) return RebootOccurrenceState.NotRun;
            return last.BootId is { } before && readBootId() is { } now && before != now
                ? RebootOccurrenceState.Rebooted
                : RebootOccurrenceState.CommandRun;
        }
        catch (JsonException ex)
        {
            logger.LogError(ex, "The record of the last planned reboot {Path} is damaged; it is deleted", RecordPath);
            TryDelete();
            return RebootOccurrenceState.Unreadable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "The record of the last planned reboot {Path} could not be read", RecordPath);
            return RebootOccurrenceState.Unreadable;
        }
    }

    public bool TryRecord(DateTime occurrenceUtc)
    {
        try
        {
            Directory.CreateDirectory(_workDirectory);
            var temporaryPath = RecordPath + ".tmp";
            using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new RebootRecord(occurrenceUtc, readBootId()), JsonOptions);
                // On the disk itself: the host goes down right after.
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, RecordPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "The planned reboot could not be recorded in {Path}", RecordPath);
            return false;
        }
    }

    private void TryDelete()
    {
        try
        {
            File.Delete(RecordPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "The damaged record {Path} could not be deleted", RecordPath);
        }
    }
}
