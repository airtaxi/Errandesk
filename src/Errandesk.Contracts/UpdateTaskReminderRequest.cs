using System.Text.Json.Serialization;

namespace Errandesk.Contracts;

/// <summary>
/// Changes a reminder of a task. Only specified properties change.
/// </summary>
public sealed record UpdateTaskReminderRequest
{
    /// <summary>New reminder time. Clearing the sent time and claim makes the reminder due again.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Optional<DateTimeOffset> At { get; init; }

    /// <summary>When set, the change applies only if the task still has this change version; otherwise the server answers 409 with the current task.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ExpectedChangeVersion { get; init; }
}
