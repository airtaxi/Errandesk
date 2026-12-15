using System.Globalization;
using Errandesk.Client.Helpers;
using Errandesk.Contracts;

namespace Errandesk.Client.Models;

/// <summary>
/// A reminder of a task.
/// </summary>
public sealed partial class TaskReminderModel(TaskReminderResponse response) : ObservableObject
{
    public Guid Id { get; } = response.Id;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText), nameof(ChangeButtonName))]
    public partial DateTimeOffset At { get; set; } = response.At;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSent))]
    public partial DateTimeOffset? SentAt { get; set; } = response.SentAt;

    public bool IsSent => SentAt is not null;

    /// <summary>
    /// The reminder time in local time, such as "Tomorrow, 9:00 AM".
    /// </summary>
    public string DisplayText => DateDisplayHelper.FormatReminder(At);

    /// <summary>
    /// The accessible name of the button that changes the reminder.
    /// </summary>
    public string ChangeButtonName => string.Format(CultureInfo.CurrentCulture, LocalizedStrings.Get("ChangeReminderButtonNameFormat"), DisplayText);

    public override string ToString() => DisplayText;

    public void Apply(TaskReminderResponse response)
    {
        At = response.At;
        SentAt = response.SentAt;
    }
}
