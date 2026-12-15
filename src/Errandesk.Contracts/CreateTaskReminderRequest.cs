namespace Errandesk.Contracts;

/// <summary>
/// Adds a reminder to a task.
/// </summary>
/// <param name="At">When to remind the user.</param>
/// <param name="Id">Client-generated ID. Adding a reminder whose ID already exists in the task changes nothing.</param>
public sealed record CreateTaskReminderRequest(DateTimeOffset At, Guid? Id = null);
