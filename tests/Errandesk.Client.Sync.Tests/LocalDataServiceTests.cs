using System.Globalization;
using System.Text.Json;
using Errandesk.Client.Sync.Tests.Infrastructure;
using Errandesk.Contracts;
using Microsoft.Data.Sqlite;

namespace Errandesk.Client.Sync.Tests;

public sealed class LocalDataServiceTests : IDisposable
{
    private static readonly Guid s_defaultListId = Guid.Parse("018f0000-0000-7000-8000-000000000001");

    private readonly TemporaryDataService _local = new();

    public LocalDataServiceTests() => _local.Data.ApplyRemoteChanges(TestData.Changes(5, [TestData.List(s_defaultListId, "Tasks", 1, isDefault: true)]), isFullSnapshot: true);

    public void Dispose() => _local.Dispose();

    [Fact]
    public void Views_OrderTasksAsTheServerDoes()
    {
        var first = _local.Data.CreateTask(new CreateTaskRequest("First", DueDate: new DateOnly(2031, 3, 20)));
        var second = _local.Data.CreateTask(new CreateTaskRequest("Second", DueDate: new DateOnly(2031, 3, 12), IsImportant: true));
        var third = _local.Data.CreateTask(new CreateTaskRequest("Third", IsInMyDay: true));
        _local.Data.UpdateTask(first.Id, new UpdateTaskRequest { IsCompleted = true });

        Assert.Equal(["Third", "Second", "First"], _local.Data.GetTasks(s_defaultListId.ToString(), includeCompleted: true).Select(task => task.Title));
        Assert.Equal(["Third", "Second"], _local.Data.GetTasks(s_defaultListId.ToString(), includeCompleted: false).Select(task => task.Title));
        Assert.Equal(["Second", "First"], _local.Data.GetTasks(TaskViews.Planned, includeCompleted: true).Select(task => task.Title));
        Assert.Equal([second.Id], _local.Data.GetTasks(TaskViews.Important, includeCompleted: true).Select(task => task.Id));
        Assert.Equal([third.Id], _local.Data.GetTasks(TaskViews.MyDay, includeCompleted: true).Select(task => task.Id));
        Assert.Equal([-2.0, -1.0, 0.0], [third.SortOrder, second.SortOrder, first.SortOrder]);
    }

    [Fact]
    public void OpenTaskCounts_LeaveOutCompletedTasks()
    {
        var otherList = _local.Data.CreateList("Groceries");
        _local.Data.CreateTask(new CreateTaskRequest("Milk", ListId: otherList.Id));
        _local.Data.CreateTask(new CreateTaskRequest("Call the bank", DueDate: new DateOnly(2031, 3, 20), IsImportant: true, IsInMyDay: true));
        var completed = _local.Data.CreateTask(new CreateTaskRequest("Pay rent", DueDate: new DateOnly(2031, 3, 12), IsImportant: true, IsInMyDay: true));
        _local.Data.UpdateTask(completed.Id, new UpdateTaskRequest { IsCompleted = true });

        var counts = _local.Data.GetOpenTaskCounts();
        Assert.Equal(1, counts.MyDay);
        Assert.Equal(1, counts.Important);
        Assert.Equal(1, counts.Planned);
        Assert.Equal(1, counts.GetListCount(s_defaultListId));
        Assert.Equal(1, counts.GetListCount(otherList.Id));

        _local.TimeProvider.Advance(TimeSpan.FromDays(1));

        Assert.Equal(0, _local.Data.GetOpenTaskCounts().MyDay);
    }

    [Fact]
    public void MyDay_ContainsOnlyTasksAddedToday()
    {
        var task = _local.Data.CreateTask(new CreateTaskRequest("Call the bank", IsInMyDay: true));
        Assert.True(_local.Data.GetTask(task.Id)!.IsInMyDay);

        _local.TimeProvider.Advance(TimeSpan.FromDays(1));

        Assert.Empty(_local.Data.GetTasks(TaskViews.MyDay, includeCompleted: true));
        Assert.False(_local.Data.GetTask(task.Id)!.IsInMyDay);
    }

    [Fact]
    public void TaskUpdates_FollowTheServerRules()
    {
        var task = _local.Data.CreateTask(new CreateTaskRequest("Water the plants"));

        var repeating = _local.Data.UpdateTask(task.Id, new UpdateTaskRequest { Recurrence = new TaskRecurrence(RecurrenceFrequency.Weekly, 0, [DayOfWeek.Friday, DayOfWeek.Thursday, DayOfWeek.Friday]) });
        Assert.Equal(new DateOnly(2031, 3, 13), repeating.DueDate);
        Assert.Equal([DayOfWeek.Thursday, DayOfWeek.Friday], repeating.Recurrence!.DaysOfWeek);
        Assert.Equal(1, repeating.Recurrence.Interval);

        var completed = _local.Data.UpdateTask(task.Id, new UpdateTaskRequest { IsCompleted = true });
        Assert.True(completed.IsCompleted);
        Assert.Equal(TemporaryDataService.DefaultStartTime, completed.CompletedAt);

        var withoutDueDate = _local.Data.UpdateTask(task.Id, new UpdateTaskRequest { DueDate = null, Body = null, IsCompleted = false });
        Assert.Null(withoutDueDate.DueDate);
        Assert.Null(withoutDueDate.Recurrence);
        Assert.Null(withoutDueDate.CompletedAt);
        Assert.Equal("", withoutDueDate.Body);

        var operation = _local.Store.GetOperations()[^1];
        Assert.Equal("PATCH", operation.Method);
        Assert.Equal("""{"body":null,"isCompleted":false,"dueDate":null}""", operation.Body);
    }

    [Fact]
    public void Steps_AreAddedAtTheEndUpdatedAndRemoved()
    {
        var task = _local.Data.CreateTask(new CreateTaskRequest("Pack"));
        _local.Data.AddStep(task.Id, "Passport");
        var withSteps = _local.Data.AddStep(task.Id, " Charger ");
        var charger = withSteps.Steps[1];
        Assert.Equal(["Passport", "Charger"], withSteps.Steps.Select(step => step.Title));
        Assert.Equal(1, charger.SortOrder);

        var updated = _local.Data.UpdateStep(task.Id, charger.Id, new UpdateTaskStepRequest { IsCompleted = true });
        Assert.True(updated.Steps[1].IsCompleted);

        var removed = _local.Data.DeleteStep(task.Id, updated.Steps[0].Id);
        Assert.Equal(["Charger"], removed.Steps.Select(step => step.Title));
        var addRequest = JsonSerializer.Deserialize(_local.Store.GetOperations()[2].Body!, ErrandeskJsonSerializerContext.Default.CreateTaskStepRequest)!;
        Assert.Equal(charger.Id, addRequest.Id);
        Assert.Equal(1, addRequest.SortOrder);
        Assert.Throws<LocalItemNotFoundException>(() => _local.Data.UpdateStep(task.Id, Guid.CreateVersion7(), new UpdateTaskStepRequest { Title = "Missing" }));
    }

    [Fact]
    public void Reminders_InCreatedTasksAreSortedTruncatedAndDeduplicated()
    {
        var secondId = Guid.CreateVersion7();
        var firstId = Guid.CreateVersion7();
        var secondAt = new DateTimeOffset(2031, 3, 11, 10, 0, 15, 123, TimeSpan.FromHours(9)).AddTicks(42);
        var firstAt = new DateTimeOffset(2031, 3, 10, 12, 0, 0, TimeSpan.Zero);

        var task = _local.Data.CreateTask(new CreateTaskRequest("Call mom", Reminders: [new CreateTaskReminderRequest(secondAt, secondId), new CreateTaskReminderRequest(firstAt, firstId), new CreateTaskReminderRequest(firstAt.AddSeconds(30))]));

        Assert.Equal([firstId, secondId], task.Reminders.Select(reminder => reminder.Id));
        Assert.Equal([firstAt, new DateTimeOffset(2031, 3, 11, 1, 0, 15, 123, TimeSpan.Zero)], task.Reminders.Select(reminder => reminder.At));
        Assert.All(task.Reminders, reminder => Assert.Null(reminder.SentAt));
        var createRequest = JsonSerializer.Deserialize(_local.Store.GetOperations()[0].Body!, ErrandeskJsonSerializerContext.Default.CreateTaskRequest)!;
        Assert.Equal([firstId, secondId], createRequest.Reminders!.Select(reminder => reminder.Id));
        Assert.Equal(task.Reminders.Select(reminder => reminder.At), createRequest.Reminders!.Select(reminder => reminder.At));
        Assert.Throws<InvalidOperationException>(() => _local.Data.CreateTask(new CreateTaskRequest("Duplicate IDs", Reminders: [new CreateTaskReminderRequest(firstAt, firstId), new CreateTaskReminderRequest(firstAt.AddHours(1), firstId)])));
        var tooManyError = Assert.Throws<LocalEditRuleException>(() => _local.Data.CreateTask(new CreateTaskRequest("Too many", Reminders: [.. Enumerable.Range(1, LocalEditRules.MaximumRemindersPerTask + 1).Select(index => new CreateTaskReminderRequest(firstAt.AddHours(index)))])));
        Assert.Equal(LocalEditRuleFailure.ReminderLimitReached, tooManyError.Failure);
    }

    [Fact]
    public void Reminders_AreAddedUpdatedAndRemovedWithOutboxOperations()
    {
        var task = _local.Data.CreateTask(new CreateTaskRequest("Pack"));
        var later = new DateTimeOffset(2031, 3, 12, 12, 0, 0, TimeSpan.Zero);
        var earlier = new DateTimeOffset(2031, 3, 11, 9, 0, 0, TimeSpan.Zero);

        _local.Data.AddReminder(task.Id, later);
        var addedEarlier = _local.Data.AddReminder(task.Id, earlier);
        Assert.Equal([earlier, later], addedEarlier.Reminders.Select(reminder => reminder.At));
        var unchanged = _local.Data.AddReminder(task.Id, earlier.AddSeconds(20));
        Assert.Equal(addedEarlier.Reminders, unchanged.Reminders);
        Assert.Equal(3, _local.Data.PendingOperationCount);

        var reminderId = addedEarlier.Reminders[0].Id;
        var laterReminderId = addedEarlier.Reminders[1].Id;
        var changedAt = later.AddHours(2);
        var updated = _local.Data.UpdateReminder(task.Id, reminderId, new UpdateTaskReminderRequest { At = changedAt });
        Assert.Equal([laterReminderId, reminderId], updated.Reminders.Select(reminder => reminder.Id));
        Assert.Equal(changedAt, updated.Reminders[1].At);
        Assert.Null(updated.Reminders[1].SentAt);

        var removed = _local.Data.DeleteReminder(task.Id, reminderId);
        Assert.Equal([later], removed.Reminders.Select(reminder => reminder.At));
        var operations = _local.Store.GetOperations();
        Assert.Equal(["POST api/tasks", $"POST api/tasks/{task.Id}/reminders", $"POST api/tasks/{task.Id}/reminders", $"PATCH api/tasks/{task.Id}/reminders/{reminderId}", $"DELETE api/tasks/{task.Id}/reminders/{reminderId}"], operations.Select(operation => $"{operation.Method} {operation.Path}"));
        Assert.Null(operations[4].Body);
        var addRequest = JsonSerializer.Deserialize(operations[1].Body!, ErrandeskJsonSerializerContext.Default.CreateTaskReminderRequest)!;
        Assert.Equal(laterReminderId, addRequest.Id);
        Assert.Equal(later, addRequest.At);
        var updateRequest = JsonSerializer.Deserialize(operations[3].Body!, ErrandeskJsonSerializerContext.Default.UpdateTaskReminderRequest)!;
        Assert.True(updateRequest.At.IsSpecified);
        Assert.Equal(changedAt, updateRequest.At.Value);
        Assert.Throws<LocalItemNotFoundException>(() => _local.Data.UpdateReminder(task.Id, Guid.CreateVersion7(), new UpdateTaskReminderRequest { At = earlier }));
    }

    [Fact]
    public void RemovingAMissingStepOrReminder_IsQuietlyQueued()
    {
        var task = _local.Data.CreateTask(new CreateTaskRequest("Pack"));
        var missingStepId = Guid.CreateVersion7();
        var missingReminderId = Guid.CreateVersion7();

        var afterStepRemoval = _local.Data.DeleteStep(task.Id, missingStepId);
        var afterReminderRemoval = _local.Data.DeleteReminder(task.Id, missingReminderId);

        Assert.Empty(afterStepRemoval.Steps);
        Assert.Empty(afterReminderRemoval.Reminders);
        var operations = _local.Store.GetOperations();
        Assert.Equal(["POST api/tasks", $"DELETE api/tasks/{task.Id}/steps/{missingStepId}", $"DELETE api/tasks/{task.Id}/reminders/{missingReminderId}"], operations.Select(operation => $"{operation.Method} {operation.Path}"));
        Assert.All(operations.Skip(1), operation => Assert.Null(operation.Body));
    }

    [Fact]
    public void ReminderTimes_MustBeBetweenTheServerYears()
    {
        var tooEarly = new DateTimeOffset(1999, 12, 31, 23, 59, 0, TimeSpan.Zero);
        var tooLate = new DateTimeOffset(9001, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var earlyCreateError = Assert.Throws<LocalEditRuleException>(() => _local.Data.CreateTask(new CreateTaskRequest("Too early", Reminders: [new CreateTaskReminderRequest(tooEarly)])));
        var lateCreateError = Assert.Throws<LocalEditRuleException>(() => _local.Data.CreateTask(new CreateTaskRequest("Too late", Reminders: [new CreateTaskReminderRequest(tooLate)])));
        Assert.Equal(LocalEditRuleFailure.ReminderTimeOutOfRange, earlyCreateError.Failure);
        Assert.Equal(LocalEditRuleFailure.ReminderTimeOutOfRange, lateCreateError.Failure);
        var task = _local.Data.CreateTask(new CreateTaskRequest("Call mom", Reminders: [new CreateTaskReminderRequest(new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)), new CreateTaskReminderRequest(new DateTimeOffset(9000, 12, 31, 23, 59, 0, TimeSpan.Zero))]));
        var earlyAddError = Assert.Throws<LocalEditRuleException>(() => _local.Data.AddReminder(task.Id, tooEarly));
        var lateUpdateError = Assert.Throws<LocalEditRuleException>(() => _local.Data.UpdateReminder(task.Id, task.Reminders[0].Id, new UpdateTaskReminderRequest { At = tooLate }));
        Assert.Equal(LocalEditRuleFailure.ReminderTimeOutOfRange, earlyAddError.Failure);
        Assert.Equal(LocalEditRuleFailure.ReminderTimeOutOfRange, lateUpdateError.Failure);
        Assert.Equal(2, _local.Data.GetTask(task.Id)!.Reminders.Count);
        Assert.Equal(1, _local.Data.PendingOperationCount);
    }

    [Fact]
    public void UpdatingAReminderTime_ClearsItsSentTimeAndMakesItDueAgain()
    {
        var reminderId = Guid.CreateVersion7();
        var originalAt = new DateTimeOffset(2031, 3, 20, 9, 0, 0, TimeSpan.Zero);
        var task = TestData.Task(Guid.CreateVersion7(), s_defaultListId, "Call mom", 7, reminders: [TestData.Reminder(reminderId, originalAt, originalAt.AddMinutes(1))]);
        _local.Data.ApplyRemoteChanges(TestData.Changes(8, tasks: [task]), isFullSnapshot: false);
        Assert.Empty(_local.Data.GetOpenTasksWithReminders());

        var changedAt = originalAt.AddHours(2);
        var updated = _local.Data.UpdateReminder(task.Id, reminderId, new UpdateTaskReminderRequest { At = changedAt });

        var reminder = Assert.Single(updated.Reminders);
        Assert.Equal(changedAt, reminder.At);
        Assert.Null(reminder.SentAt);
        Assert.Equal([task.Id], _local.Data.GetOpenTasksWithReminders().Select(taskWithReminder => taskWithReminder.Id));
    }

    [Fact]
    public void Reminders_EnforceTheLimitAndIgnoreDuplicateIds()
    {
        var start = new DateTimeOffset(2031, 3, 11, 9, 0, 0, TimeSpan.Zero);
        var task = _local.Data.CreateTask(new CreateTaskRequest("Busy day", Reminders: [new CreateTaskReminderRequest(start)]));
        for (var index = 1; index < LocalEditRules.MaximumRemindersPerTask; index++) _local.Data.AddReminder(task.Id, start.AddHours(index));
        var fullTask = _local.Data.GetTask(task.Id)!;
        Assert.Equal(LocalEditRules.MaximumRemindersPerTask, fullTask.Reminders.Count);

        var operationCount = _local.Data.PendingOperationCount;
        var limitError = Assert.Throws<LocalEditRuleException>(() => _local.Data.AddReminder(task.Id, start.AddHours(20)));
        Assert.Equal(LocalEditRuleFailure.ReminderLimitReached, limitError.Failure);
        Assert.Equal(operationCount, _local.Data.PendingOperationCount);

        var duplicateId = Guid.CreateVersion7();
        var duplicateTask = _local.Data.CreateTask(new CreateTaskRequest("Duplicate ID", Reminders: [new CreateTaskReminderRequest(start.AddDays(1), duplicateId)]));
        var duplicateOperationCount = _local.Data.PendingOperationCount;
        var unchanged = _local.Data.AddReminder(duplicateTask.Id, start.AddDays(2), duplicateId);
        Assert.Equal([duplicateId], unchanged.Reminders.Select(reminder => reminder.Id));
        Assert.Equal(duplicateOperationCount, _local.Data.PendingOperationCount);

        _local.Data.DeleteReminder(task.Id, fullTask.Reminders[0].Id);
        var added = _local.Data.AddReminder(task.Id, start.AddHours(20));
        Assert.Equal(LocalEditRules.MaximumRemindersPerTask, added.Reminders.Count);
    }

    [Fact]
    public void Store_ReminderIndex_HoldsTheEarliestUnsentReminderOfOpenTasks()
    {
        var start = new DateTimeOffset(2031, 3, 11, 9, 0, 0, TimeSpan.Zero);
        var openTask = TestData.Task(Guid.CreateVersion7(), s_defaultListId, "Open task", 6, reminders: [TestData.Reminder(Guid.CreateVersion7(), start.AddHours(2)), TestData.Reminder(Guid.CreateVersion7(), start, start.AddMinutes(1)), TestData.Reminder(Guid.CreateVersion7(), start.AddHours(1))]);
        var sentTask = TestData.Task(Guid.CreateVersion7(), s_defaultListId, "Sent task", 7, reminders: [TestData.Reminder(Guid.CreateVersion7(), start, start.AddMinutes(1))]);
        var completedTask = TestData.Task(Guid.CreateVersion7(), s_defaultListId, "Completed task", 8, reminders: [TestData.Reminder(Guid.CreateVersion7(), start)]) with { IsCompleted = true };
        _local.Data.ApplyRemoteChanges(TestData.Changes(9, tasks: [openTask, sentTask, completedTask]), isFullSnapshot: false);

        Assert.Equal([openTask.Id], _local.Data.GetOpenTasksWithReminders().Select(task => task.Id));
        using var connection = new SqliteConnection($"Data Source={_local.DatabasePath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT next_reminder_at FROM tasks WHERE id = $id";
        command.Parameters.AddWithValue("$id", openTask.Id.ToString("D"));
        Assert.Equal(start.AddHours(1).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture), command.ExecuteScalar());
    }

    [Fact]
    public void DeletingAList_DeletesItsTasksLocally()
    {
        var list = _local.Data.CreateList(" Groceries ");
        var task = _local.Data.CreateTask(new CreateTaskRequest("Milk", ListId: list.Id));
        ChangesResponse? changes = null;
        _local.Data.Changed += (_, raisedChanges) => changes = raisedChanges;

        _local.Data.DeleteList(list.Id);

        Assert.Equal("Groceries", list.Name);
        Assert.Equal(1, list.SortOrder);
        Assert.Null(_local.Data.GetList(list.Id));
        Assert.Null(_local.Data.GetTask(task.Id));
        Assert.Equal([list.Id], changes!.DeletedLists.Select(tombstone => tombstone.Id));
        Assert.Equal([task.Id], changes.DeletedTasks.Select(tombstone => tombstone.Id));
        Assert.Equal(["POST api/lists", "POST api/tasks", $"DELETE api/lists/{list.Id}"], _local.Store.GetOperations().Select(operation => $"{operation.Method} {operation.Path}"));
    }

    [Fact]
    public void ListChangesFromTheServer_DropTasksOfListsWhoseDeletionIsPending()
    {
        var list = _local.Data.CreateList("Groceries");
        _local.Data.DeleteList(list.Id);

        _local.Data.ApplyRemoteChanges(TestData.Changes(9, tasks: [TestData.Task(Guid.CreateVersion7(), list.Id, "Added elsewhere", 8)]), isFullSnapshot: false);

        Assert.Empty(_local.Data.GetTasks(list.Id.ToString(), includeCompleted: true));
    }

    [Fact]
    public void Notes_AreSearchedFilteredAndCountedByTag()
    {
        _local.Data.CreateNote(new CreateNoteRequest("Trip to Busan", "Visit the 회의록을 beach", Tags: ["#Travel", "Korea", "travel"], IsPinned: false));
        _local.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        _local.Data.CreateNote(new CreateNoteRequest("Recipes", "Kimchi stew", Tags: ["food"]));
        _local.TimeProvider.Advance(TimeSpan.FromMinutes(1));
        var pinned = _local.Data.CreateNote(new CreateNoteRequest("Pinned", "", IsPinned: true));

        Assert.Equal(["Pinned", "Recipes", "Trip to Busan"], _local.Data.GetNotes(null, null, null).Select(note => note.Title));
        Assert.Equal(["Trip to Busan"], _local.Data.GetNotes("busan 회의록", null, null).Select(note => note.Title));
        Assert.Equal(["Trip to Busan"], _local.Data.GetNotes("TRAV", null, null).Select(note => note.Title));
        Assert.Equal(["Trip to Busan"], _local.Data.GetNotes(null, "#Travel", null).Select(note => note.Title));
        Assert.Equal([new TagResponse("food", 1), new TagResponse("korea", 1), new TagResponse("travel", 1)], _local.Data.GetTags());
        Assert.True(pinned.IsPinned);
    }

    [Fact]
    public void LinkedNotes_AreShownOnTasksAndChangesReportTheAffectedTasks()
    {
        var task = _local.Data.CreateTask(new CreateTaskRequest("Plan trip"));
        var note = _local.Data.CreateNote(new CreateNoteRequest("Itinerary", "Day 1\n\n  Day 2", LinkedTaskIds: [task.Id, Guid.CreateVersion7()]));
        Assert.Equal([task.Id], note.LinkedTaskIds);
        var summary = Assert.Single(_local.Data.GetTask(task.Id)!.LinkedNotes);
        Assert.Equal("Day 1 Day 2", summary.Excerpt);

        var changedTaskIds = new List<Guid>();
        _local.Data.Changed += (_, changes) => changedTaskIds.AddRange(changes.Tasks.Select(changedTask => changedTask.Id));
        _local.Data.UpdateNote(note.Id, new UpdateNoteRequest { Title = "Final itinerary" });
        Assert.Equal("Final itinerary", Assert.Single(_local.Data.GetTask(task.Id)!.LinkedNotes).Title);

        _local.Data.UnlinkNoteFromTask(note.Id, task.Id);
        Assert.Empty(_local.Data.GetTask(task.Id)!.LinkedNotes);
        _local.Data.LinkNoteToTask(note.Id, task.Id);
        _local.Data.LinkNoteToTask(note.Id, task.Id);
        Assert.Single(_local.Data.GetTask(task.Id)!.LinkedNotes);
        Assert.Equal([note.Id], _local.Data.GetNotes(null, null, task.Id).Select(linkedNote => linkedNote.Id));

        _local.Data.DeleteNote(note.Id);
        Assert.Empty(_local.Data.GetTask(task.Id)!.LinkedNotes);
        Assert.Equal([task.Id, task.Id, task.Id, task.Id], changedTaskIds);
        Assert.Equal(["POST api/tasks", "POST api/notes", $"PATCH api/notes/{note.Id}", $"DELETE api/notes/{note.Id}/linked-tasks/{task.Id}", $"PUT api/notes/{note.Id}/linked-tasks/{task.Id}", $"DELETE api/notes/{note.Id}"], _local.Store.GetOperations().Select(operation => $"{operation.Method} {operation.Path}"));
    }

    [Fact]
    public void ChangesToMissingItems_Throw()
    {
        Assert.Throws<LocalItemNotFoundException>(() => _local.Data.UpdateTask(Guid.CreateVersion7(), new UpdateTaskRequest { Title = "Missing" }));
        Assert.Throws<LocalItemNotFoundException>(() => _local.Data.CreateTask(new CreateTaskRequest("Nowhere", ListId: Guid.CreateVersion7())));
        Assert.Throws<LocalItemNotFoundException>(() => _local.Data.UpdateNote(Guid.CreateVersion7(), new UpdateNoteRequest { Title = "Missing" }));
        Assert.Equal(0, _local.Data.PendingOperationCount);
    }

    [Fact]
    public void Store_KeepsDataAndOutboxAfterReopening()
    {
        var path = Path.Combine(Path.GetTempPath(), "errandesk-sync-tests", $"{Guid.NewGuid():N}.db");
        try
        {
            Guid taskId;
            using (var store = LocalStore.Open(path))
            {
                var data = new LocalDataService(store, TimeProvider.System);
                data.ApplyRemoteChanges(TestData.Changes(3, [TestData.List(s_defaultListId, "Tasks", 1, isDefault: true)]), isFullSnapshot: true);
                taskId = data.CreateTask(new CreateTaskRequest("Survives a restart")).Id;
            }

            using var reopenedStore = LocalStore.Open(path);
            Assert.Equal(3, reopenedStore.Version);
            Assert.Equal("Survives a restart", reopenedStore.GetTask(taskId)?.Title);
            Assert.Equal(taskId, reopenedStore.PeekOperation()?.EntityId);
        }
        finally { LocalStore.Delete(path); }
    }
}
