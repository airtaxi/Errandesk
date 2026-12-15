namespace Errandesk.Contracts;

/// <summary>
/// A reminder inside a task. Reminders are personal, also in shared lists.
/// </summary>
/// <param name="Id">Reminder ID.</param>
/// <param name="At">When the reminder is due, in UTC.</param>
/// <param name="SentAt">When the reminder was sent, or <see langword="null"/> when it was not sent yet.</param>
public sealed record TaskReminderResponse(Guid Id, DateTimeOffset At, DateTimeOffset? SentAt);
