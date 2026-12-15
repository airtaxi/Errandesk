using System.Collections.ObjectModel;
using System.Globalization;
using Errandesk.Client.Helpers;
using Errandesk.Contracts;

namespace Errandesk.Client.Models;

/// <summary>
/// A task as shown in a task row and in the detail pane.
/// </summary>
public sealed partial class TaskItemModel : ObservableObject
{
    private const int MaximumReminderCount = 10;

    public TaskItemModel(TaskItemResponse response, TaskViewKind viewKind)
    {
        Id = response.Id;
        ViewKind = viewKind;
        Apply(response);
    }

    public Guid Id { get; }

    /// <summary>
    /// The kind of view that shows the task, which decides the parts of the metadata line.
    /// </summary>
    public TaskViewKind ViewKind { get; }

    public long ChangeVersion { get; private set; }

    public ObservableCollection<TaskStepModel> Steps { get; } = [];

    public ObservableCollection<TaskReminderModel> Reminders { get; } = [];

    public ObservableCollection<LinkedNoteModel> LinkedNotes { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLinkedNotes), nameof(LinkedNoteCountText), nameof(HasMetadata))]
    public partial int LinkedNoteCount { get; set; }

    [ObservableProperty]
    public partial Guid ListId { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListNameVisible), nameof(HasMetadata))]
    public partial string ListName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Body { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsImportant { get; set; }

    [ObservableProperty]
    public partial bool IsCompleted { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDueDate), nameof(DueDateText), nameof(RowReminderText), nameof(HasMetadata))]
    public partial DateOnly? DueDate { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMyDayLabelVisible), nameof(HasMetadata))]
    public partial bool IsInMyDay { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecurrence), nameof(RecurrenceText), nameof(HasMetadata))]
    public partial TaskRecurrence? Recurrence { get; set; }

    [ObservableProperty]
    public partial double SortOrder { get; set; }

    [ObservableProperty]
    public partial DateTimeOffset CreatedAt { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSteps), nameof(StepsProgressText), nameof(HasMetadata))]
    public partial int StepCount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepsProgressText))]
    public partial int CompletedStepCount { get; set; }

    public bool IsListNameVisible => ViewKind != TaskViewKind.List && !string.IsNullOrEmpty(ListName);

    public bool IsMyDayLabelVisible => IsInMyDay && ViewKind != TaskViewKind.MyDay;

    public bool HasSteps => StepCount > 0;

    public bool HasDueDate => DueDate is not null;

    public bool HasLinkedNotes => LinkedNoteCount > 0;

    public string LinkedNoteCountText => string.Format(CultureInfo.CurrentCulture, LocalizedStrings.Get(LinkedNoteCount == 1 ? "LinkedNoteCountSingularFormat" : "LinkedNoteCountFormat"), LinkedNoteCount);

    /// <summary>
    /// The earliest reminder that was not sent yet.
    /// </summary>
    public TaskReminderModel? NextReminder => Reminders.FirstOrDefault(reminder => !reminder.IsSent);

    public bool HasReminder => NextReminder is not null;

    public bool HasReminders => Reminders.Count > 0;

    /// <summary>
    /// The next reminder in the task row: only the time of day when it falls on the due date shown beside it,
    /// followed by the number of other unsent reminders when the task has more.
    /// </summary>
    public string RowReminderText
    {
        get
        {
            if (NextReminder is not { } nextReminder) return string.Empty;
            var nextText = DueDate == DateOnly.FromDateTime(nextReminder.At.ToLocalTime().DateTime) ? DateDisplayHelper.FormatTime(nextReminder.At) : DateDisplayHelper.FormatReminder(nextReminder.At);
            var otherUnsentReminderCount = Reminders.Count(reminder => !reminder.IsSent) - 1;
            if (otherUnsentReminderCount <= 0) return nextText;
            return string.Format(CultureInfo.CurrentCulture, LocalizedStrings.Get("ReminderRowFormat"), nextText, otherUnsentReminderCount);
        }
    }

    public bool IsReminderLimitReached => Reminders.Count >= MaximumReminderCount;

    public bool HasRecurrence => Recurrence is not null;

    /// <summary>
    /// The repeat rule, such as "Weekdays" or "Every 2 weeks on Mon"; empty when the task does not repeat.
    /// </summary>
    public string RecurrenceText => Recurrence is { } recurrence ? RecurrenceDisplayHelper.Describe(recurrence) : string.Empty;

    public bool HasMetadata => IsListNameVisible || IsMyDayLabelVisible || HasSteps || HasDueDate || HasReminder || HasRecurrence || HasLinkedNotes;

    public string StepsProgressText => string.Format(CultureInfo.CurrentCulture, LocalizedStrings.Get("StepsProgressFormat"), CompletedStepCount, StepCount);

    public string DueDateText => DueDate is { } dueDate ? DateDisplayHelper.FormatDueDate(dueDate, DateDisplayHelper.Today) : string.Empty;

    /// <summary>
    /// The title, which list items use as their accessible name.
    /// </summary>
    public override string ToString() => Title;

    /// <summary>
    /// Copies the values of <paramref name="response"/> unless it is older than the values already shown.
    /// </summary>
    /// <returns><see langword="true"/> when the values were copied.</returns>
    public bool Apply(TaskItemResponse response)
    {
        if (response.ChangeVersion < ChangeVersion) return false;

        ChangeVersion = response.ChangeVersion;
        ListId = response.ListId;
        Title = response.Title;
        Body = response.Body;
        IsImportant = response.IsImportant;
        IsCompleted = response.IsCompleted;
        DueDate = response.DueDate;
        IsInMyDay = response.IsInMyDay;
        if (!AreSameRecurrence(Recurrence, response.Recurrence)) Recurrence = response.Recurrence;
        SortOrder = response.SortOrder;
        CreatedAt = response.CreatedAt;
        ApplySteps(response.Steps);
        ApplyReminders(response.Reminders);
        ApplyLinkedNotes(response.LinkedNotes);
        return true;
    }

    private static bool AreSameRecurrence(TaskRecurrence? first, TaskRecurrence? second)
    {
        if (first is null || second is null) return first is null && second is null;
        return first.Frequency == second.Frequency && first.Interval == second.Interval && (first.DaysOfWeek ?? []).SequenceEqual(second.DaysOfWeek ?? []);
    }

    private void ApplyLinkedNotes(IReadOnlyList<NoteSummaryResponse> linkedNotes)
    {
        var hasSameNotes = LinkedNotes.Count == linkedNotes.Count && LinkedNotes.Zip(linkedNotes).All(pair => pair.First.Id == pair.Second.Id && pair.First.UpdatedAt == pair.Second.UpdatedAt);
        if (!hasSameNotes)
        {
            LinkedNotes.Clear();
            foreach (var linkedNote in linkedNotes) LinkedNotes.Add(new LinkedNoteModel(linkedNote));
        }

        LinkedNoteCount = linkedNotes.Count;
    }

    private void ApplySteps(IReadOnlyList<TaskStepResponse> steps)
    {
        var hasSameSteps = Steps.Count == steps.Count && Steps.Select(step => step.Id).SequenceEqual(steps.Select(step => step.Id));
        if (hasSameSteps)
        {
            for (var index = 0; index < steps.Count; index++)
            {
                Steps[index].Apply(steps[index]);
            }
        }
        else
        {
            Steps.Clear();
            foreach (var step in steps) Steps.Add(new TaskStepModel(step));
        }

        StepCount = steps.Count;
        CompletedStepCount = steps.Count(step => step.IsCompleted);
    }

    private void ApplyReminders(IReadOnlyList<TaskReminderResponse> reminders)
    {
        var hasSameReminders = Reminders.Count == reminders.Count && Reminders.Select(reminder => reminder.Id).SequenceEqual(reminders.Select(reminder => reminder.Id));
        if (hasSameReminders)
        {
            for (var index = 0; index < reminders.Count; index++)
            {
                Reminders[index].Apply(reminders[index]);
            }
        }
        else
        {
            Reminders.Clear();
            foreach (var reminder in reminders) Reminders.Add(new TaskReminderModel(reminder));
        }

        OnPropertyChanged(nameof(HasReminder));
        OnPropertyChanged(nameof(HasReminders));
        OnPropertyChanged(nameof(NextReminder));
        OnPropertyChanged(nameof(RowReminderText));
        OnPropertyChanged(nameof(IsReminderLimitReached));
        OnPropertyChanged(nameof(HasMetadata));
    }
}
