namespace Errandesk.Server.Agent;

/// <summary>
/// The result of a reminder tool.
/// </summary>
/// <param name="TaskId">ID of the task.</param>
/// <param name="Title">Title of the task.</param>
/// <param name="ReminderId">ID of the added or removed reminder.</param>
/// <param name="ReminderLocalTime">The added reminder as local date and time (yyyy-MM-ddTHH:mm) in the user's time zone, or <see langword="null"/> when the reminder was removed.</param>
/// <param name="TimeZone">The user's time zone.</param>
public sealed record AgentReminderResult(Guid TaskId, string Title, Guid? ReminderId, string? ReminderLocalTime, string TimeZone);
