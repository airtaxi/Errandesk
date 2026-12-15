using System.Net;
using Errandesk.Contracts;
using Errandesk.Server.Agent;
using Errandesk.Server.Data;
using Errandesk.Server.Services;
using Errandesk.Server.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Errandesk.Server.Tests.Agent;

public sealed class ReminderAndRecurrenceToolTests(MongoDbContainerFixture mongoDb)
{
    private const string TasksPath = "/api/tasks";

    [Fact]
    public async Task AddReminder_ConvertsTheLocalTimeOfTheUserAndRemoveReminderDeletesIt()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb);
        var alice = await server.RegisterAsync("alice", timeZone: "Asia/Seoul");
        var task = await alice.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest("Call the bank"), HttpStatusCode.Created);
        var context = new AgentRunContext(alice.Id, null);
        var toolset = CreateToolset(server, context);
        var cancellationToken = TestContext.Current.CancellationToken;

        var addResult = Assert.IsType<AgentReminderResult>(await toolset.AddReminderAsync(task.Id, "2031-03-11T09:30", cancellationToken: cancellationToken));
        var withReminder = await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{task.Id}");
        var reminder = Assert.Single(withReminder.Reminders);
        var secondAddResult = Assert.IsType<AgentReminderResult>(await toolset.AddReminderAsync(task.Id, "2031-03-11T18:00", cancellationToken: cancellationToken));
        var withTwoReminders = await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{task.Id}");
        var duplicateMinuteResult = await toolset.AddReminderAsync(task.Id, "2031-03-11T09:30", cancellationToken: cancellationToken);
        var beforeRemove = await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{task.Id}");
        var removeResult = Assert.IsType<AgentReminderResult>(await toolset.RemoveReminderAsync(task.Id, reminder.Id, cancellationToken: cancellationToken));

        Assert.Equal(new DateTimeOffset(2031, 3, 11, 0, 30, 0, TimeSpan.Zero), reminder.At);
        Assert.Equal(new AgentReminderResult(task.Id, "Call the bank", reminder.Id, "2031-03-11T09:30", "Asia/Seoul"), addResult);
        Assert.Equal(2, withTwoReminders.Reminders.Count);
        Assert.Equal(secondAddResult.ReminderId, withTwoReminders.Reminders[1].Id);
        Assert.Equal(reminder.Id, Assert.IsType<AgentReminderResult>(duplicateMinuteResult).ReminderId);
        Assert.Equal(2, beforeRemove.Reminders.Count);
        Assert.Equal(new AgentReminderResult(task.Id, "Call the bank", reminder.Id, null, "Asia/Seoul"), removeResult);
        Assert.Equal([secondAddResult.ReminderId], (await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{task.Id}")).Reminders.Select(storedReminder => (Guid?)storedReminder.Id));
        Assert.NotNull(context.ToolCalls[0].AgentActionId);
        Assert.NotNull(context.ToolCalls[1].AgentActionId);
        Assert.Null(context.ToolCalls[2].AgentActionId);
        Assert.NotNull(context.ToolCalls[3].AgentActionId);
    }

    [Fact]
    public async Task AddAndRemoveReminder_CanBeUndoneAndRestoreTheRemindersArray()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb);
        var alice = await server.RegisterAsync("alice");
        var task = await alice.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest("Call the bank"), HttpStatusCode.Created);
        var context = new AgentRunContext(alice.Id, null);
        var toolset = CreateToolset(server, context);
        var cancellationToken = TestContext.Current.CancellationToken;

        var addResult = Assert.IsType<AgentReminderResult>(await toolset.AddReminderAsync(task.Id, "2031-03-11T09:30", cancellationToken: cancellationToken));
        var addActionId = Assert.NotNull(Assert.Single(context.ToolCalls).AgentActionId);
        var addAction = await server.FindRawAsync(server.Database.AgentActions, addActionId);
        Assert.Empty(BsonSerializer.Deserialize<TaskDocument>(Assert.Single(addAction.Entities).Before!).Reminders);
        Assert.Equal(addResult.ReminderId, Assert.Single(BsonSerializer.Deserialize<TaskDocument>(Assert.Single(addAction.Entities).After).Reminders).Id);
        await alice.Client.SendAsync<AgentActionResponse>(HttpMethod.Post, $"/api/agent-actions/{addActionId}/undo");
        Assert.Empty((await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{task.Id}")).Reminders);

        var reminderTime = ApiTestServer.DefaultStartTime.AddHours(2);
        var reminderId = Guid.CreateVersion7();
        await alice.Client.PostAsync<TaskItemResponse>($"{TasksPath}/{task.Id}/reminders", new CreateTaskReminderRequest(reminderTime, reminderId));
        var reminderFilter = Builders<TaskReminderDocument>.Filter.Eq(reminder => reminder.Id, reminderId);
        var taskFilter = Builders<TaskDocument>.Filter.Eq(stored => stored.Id, task.Id) & Builders<TaskDocument>.Filter.ElemMatch(stored => stored.Reminders, reminderFilter);
        await server.Database.Tasks.UpdateOneAsync(taskFilter, Builders<TaskDocument>.Update.Set("reminders.$.sentAt", ApiTestServer.DefaultStartTime.UtcDateTime), cancellationToken: cancellationToken);

        var removeResult = Assert.IsType<AgentReminderResult>(await toolset.RemoveReminderAsync(task.Id, reminderId, cancellationToken: cancellationToken));
        var removeActionId = context.ToolCalls[1].AgentActionId!.Value;
        Assert.Equal(reminderId, removeResult.ReminderId);
        Assert.Empty((await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{task.Id}")).Reminders);
        await alice.Client.SendAsync<AgentActionResponse>(HttpMethod.Post, $"/api/agent-actions/{removeActionId}/undo");

        var restoredReminder = Assert.Single((await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{task.Id}")).Reminders);
        Assert.Equal(reminderId, restoredReminder.Id);
        Assert.Equal(reminderTime, restoredReminder.At);
        Assert.Equal(ApiTestServer.DefaultStartTime, restoredReminder.SentAt);
    }

    [Fact]
    public async Task ReminderTools_ReturnAnErrorForAnUnreadableTimeOrAnUnknownItem()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb);
        var alice = await server.RegisterAsync("alice");
        var task = await alice.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest("Call the bank"), HttpStatusCode.Created);
        var toolset = CreateToolset(server, new AgentRunContext(alice.Id, null));
        var cancellationToken = TestContext.Current.CancellationToken;

        Assert.IsType<AgentToolError>(await toolset.AddReminderAsync(task.Id, "tomorrow morning", cancellationToken: cancellationToken));
        Assert.IsType<AgentToolError>(await toolset.AddReminderAsync(task.Id, null!, cancellationToken: cancellationToken));
        Assert.IsType<AgentToolError>(await toolset.AddReminderAsync(Guid.CreateVersion7(), "2031-03-11T09:30", cancellationToken: cancellationToken));
        Assert.IsType<AgentToolError>(await toolset.RemoveReminderAsync(task.Id, Guid.CreateVersion7(), cancellationToken: cancellationToken));
    }

    [Fact]
    public async Task SetRecurrence_SetsWeekdaysWeeklyDaysAndStopsRepeating()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb);
        var alice = await server.RegisterAsync("alice");
        var task = await alice.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest("Stand-up"), HttpStatusCode.Created);
        var toolset = CreateToolset(server, new AgentRunContext(alice.Id, null));
        var cancellationToken = TestContext.Current.CancellationToken;

        var weekdays = Assert.IsType<TaskItemResponse>(await toolset.SetRecurrenceAsync(task.Id, "weekdays", cancellationToken: cancellationToken));
        var weekly = Assert.IsType<TaskItemResponse>(await toolset.SetRecurrenceAsync(task.Id, "Weekly", 2, ["thursday", "Monday"], cancellationToken));
        var stopped = Assert.IsType<TaskItemResponse>(await toolset.SetRecurrenceAsync(task.Id, "none", cancellationToken: cancellationToken));

        Assert.Equal(new DateOnly(2031, 3, 10), weekdays.DueDate);
        Assert.Equal(RecurrenceFrequency.Weekly, weekdays.Recurrence?.Frequency);
        Assert.Equal(TaskRecurrenceRules.Weekdays, weekdays.Recurrence?.DaysOfWeek);
        Assert.Equal(2, weekly.Recurrence?.Interval);
        Assert.Equal([DayOfWeek.Monday, DayOfWeek.Thursday], weekly.Recurrence?.DaysOfWeek);
        Assert.Null(stopped.Recurrence);
        Assert.Equal(new DateOnly(2031, 3, 10), stopped.DueDate);
        Assert.IsType<AgentToolError>(await toolset.SetRecurrenceAsync(task.Id, "hourly", cancellationToken: cancellationToken));
        Assert.IsType<AgentToolError>(await toolset.SetRecurrenceAsync(task.Id, "weekly", 1, ["someday"], cancellationToken: cancellationToken));
        Assert.IsType<AgentToolError>(await toolset.SetRecurrenceAsync(task.Id, "daily", 0, cancellationToken: cancellationToken));
    }

    [Fact]
    public async Task CompleteTask_RecordsTheNextOccurrenceSoUndoRemovesIt()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb);
        var alice = await server.RegisterAsync("alice");
        var task = await alice.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest("Water plants", DueDate: new DateOnly(2031, 3, 10), Recurrence: new TaskRecurrence(RecurrenceFrequency.Daily)), HttpStatusCode.Created);
        var context = new AgentRunContext(alice.Id, null);
        var toolset = CreateToolset(server, context);

        var completed = Assert.IsType<TaskItemResponse>(await toolset.CompleteTaskAsync(task.Id, cancellationToken: TestContext.Current.CancellationToken));
        var nextOccurrenceId = Assert.NotNull(completed.NextOccurrenceId);
        var action = await server.FindRawAsync(server.Database.AgentActions, Assert.NotNull(Assert.Single(context.ToolCalls).AgentActionId));

        Assert.Equal([task.Id, nextOccurrenceId], action.Entities.Select(entity => entity.EntityId));
        Assert.Null(action.Entities[1].Before);
        Assert.Equal(new DateOnly(2031, 3, 11), (await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{nextOccurrenceId}")).DueDate);

        await alice.Client.SendAsync<AgentActionResponse>(HttpMethod.Post, $"/api/agent-actions/{action.Id}/undo");

        var reopened = await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{task.Id}");
        Assert.False(reopened.IsCompleted);
        Assert.Null(reopened.NextOccurrenceId);
        await alice.Client.SendExpectingProblemAsync(HttpMethod.Get, $"{TasksPath}/{nextOccurrenceId}", null, HttpStatusCode.NotFound);
    }

    private static AgentToolset CreateToolset(ApiTestServer server, AgentRunContext context) => server.Services.GetRequiredService<AgentToolsetFactory>().Create(context);
}
