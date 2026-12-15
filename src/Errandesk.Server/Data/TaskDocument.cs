namespace Errandesk.Server.Data;

/// <summary>
/// A task with its embedded steps and reminders.
/// </summary>
public sealed class TaskDocument : DocumentBase
{
    public Guid ListId { get; set; }

    public string Title { get; set; } = "";

    /// <summary>Plain-text note, empty when there is none.</summary>
    public string Body { get; set; } = "";

    public bool IsImportant { get; set; }

    public bool IsCompleted { get; set; }

    public DateTime? CompletedAt { get; set; }

    public DateOnly? DueDate { get; set; }

    /// <summary>The owner's My Day date. The task is in a user's My Day while their date equals today in their time zone.</summary>
    public DateOnly? MyDayDate { get; set; }

    /// <summary>My Day dates of members of a shared list, one per user. The owner's date is <see cref="MyDayDate"/>.</summary>
    public List<TaskMyDayDocument> MemberMyDayDates { get; set; } = [];

    /// <summary>Users who could see the task before it moved to a list they cannot see. The change feed tells them to drop it. A user who can see the task again is taken off this list.</summary>
    public List<Guid> RevokedUserIds { get; set; } = [];

    public double SortOrder { get; set; }

    public List<TaskStepDocument> Steps { get; set; } = [];

    public List<TaskReminderDocument> Reminders { get; set; } = [];

    /// <summary>The repeat rule, or <see langword="null"/> when the task does not repeat.</summary>
    public TaskRecurrenceDocument? Recurrence { get; set; }

    /// <summary>ID of the occurrence created when this repeating task was completed. Set once, so completing again never creates another occurrence.</summary>
    public Guid? NextOccurrenceId { get; set; }

    /// <summary>Service the task was imported from, one of <see cref="Errandesk.Contracts.ImportSources"/>, or <see langword="null"/> for tasks created in Errandesk.</summary>
    public string? ExternalSource { get; set; }

    /// <summary>ID of the task in <see cref="ExternalSource"/>.</summary>
    public string? ExternalId { get; set; }

    /// <summary>Returns the reminder with the given ID that belongs to <paramref name="userId"/>, or <see langword="null"/> when there is none.</summary>
    public TaskReminderDocument? FindReminder(Guid reminderId, Guid userId) => Reminders.Find(reminder => reminder.Id == reminderId && reminder.UserId == userId);

    /// <summary>Adds a reminder for <paramref name="userId"/> at the given UTC time.</summary>
    public TaskReminderDocument AddReminder(Guid reminderId, Guid userId, DateTime at)
    {
        var reminder = new TaskReminderDocument { Id = reminderId, UserId = userId, At = at };
        Reminders.Add(reminder);
        return reminder;
    }

    /// <summary>Changes the time of <paramref name="reminder"/> and clears its sent time and claim so it is sent again.</summary>
    public void UpdateReminder(TaskReminderDocument reminder, DateTime at)
    {
        reminder.At = at;
        reminder.SentAt = null;
        reminder.ClaimedAt = null;
        reminder.ClaimId = null;
    }

    /// <summary>Removes <paramref name="reminder"/> from the task.</summary>
    public void RemoveReminder(TaskReminderDocument reminder) => Reminders.Remove(reminder);

    /// <summary>The My Day date of <paramref name="userId"/>, or <see langword="null"/> when the task is not in that user's My Day.</summary>
    public DateOnly? GetMyDayDate(Guid userId) => userId == OwnerUserId ? MyDayDate : MemberMyDayDates.Find(entry => entry.UserId == userId)?.Date;

    /// <summary>Sets or removes the My Day date of <paramref name="userId"/> without touching other users' My Day.</summary>
    public void SetMyDayDate(Guid userId, DateOnly? date)
    {
        if (userId == OwnerUserId)
        {
            MyDayDate = date;
            return;
        }

        MemberMyDayDates.RemoveAll(entry => entry.UserId == userId);
        if (date is { } myDayDate) MemberMyDayDates.Add(new TaskMyDayDocument { UserId = userId, Date = myDayDate });
    }

    /// <summary>Makes <paramref name="newOwnerUserId"/> the owner, keeping every user's My Day date.</summary>
    public void ChangeOwner(Guid newOwnerUserId)
    {
        if (newOwnerUserId == OwnerUserId) return;

        var previousOwnerUserId = OwnerUserId;
        var previousOwnerMyDayDate = MyDayDate;
        var newOwnerMyDayDate = GetMyDayDate(newOwnerUserId);
        MemberMyDayDates.RemoveAll(entry => entry.UserId == newOwnerUserId);
        OwnerUserId = newOwnerUserId;
        MyDayDate = newOwnerMyDayDate;
        SetMyDayDate(previousOwnerUserId, previousOwnerMyDayDate);
    }
}
