using System.Net;
using System.Text;
using Errandesk.Contracts;
using Errandesk.Server.Data;
using Errandesk.Server.Services;
using Errandesk.Server.Tests.Infrastructure;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Errandesk.Server.Tests.Api;

public sealed class ReminderEndpointTests(MongoDbContainerFixture mongoDb)
{
    private const string TasksPath = "/api/tasks";

    [Fact]
    public async Task Reminders_AreOrderedByTimeAndStoredWithTheDocumentShape()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb);
        var alice = await server.RegisterAsync("alice");
        var firstId = Guid.CreateVersion7();
        var secondId = Guid.CreateVersion7();
        var firstTime = ApiTestServer.DefaultStartTime.AddHours(1);
        var secondTime = ApiTestServer.DefaultStartTime.AddHours(2);

        var created = await alice.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest("Call mom", Reminders: [new CreateTaskReminderRequest(secondTime, secondId), new CreateTaskReminderRequest(firstTime, firstId)]), HttpStatusCode.Created);

        Assert.Equal([firstId, secondId], created.Reminders.Select(reminder => reminder.Id));
        Assert.Equal([firstTime, secondTime], created.Reminders.Select(reminder => reminder.At));
        Assert.All(created.Reminders, reminder => Assert.Null(reminder.SentAt));
        var document = await server.Database.Tasks.Database.GetCollection<BsonDocument>(MongoCollectionNames.Tasks).Find(Builders<BsonDocument>.Filter.Eq("_id", new BsonBinaryData(created.Id, GuidRepresentation.Standard))).SingleAsync(TestContext.Current.CancellationToken);
        var storedReminder = document["reminders"].AsBsonArray.Select(reminder => reminder.AsBsonDocument).Single(reminder => reminder["_id"].AsBsonBinaryData.ToGuid(GuidRepresentation.Standard) == firstId);
        Assert.Equal(firstId, storedReminder["_id"].AsBsonBinaryData.ToGuid(GuidRepresentation.Standard));
        Assert.Equal(alice.Id, storedReminder["userId"].AsBsonBinaryData.ToGuid(GuidRepresentation.Standard));
        Assert.Equal(firstTime.UtcDateTime, storedReminder["at"].ToUniversalTime());
        Assert.True(storedReminder["sentAt"].IsBsonNull);
        Assert.True(storedReminder["claimedAt"].IsBsonNull);
        Assert.True(storedReminder["claimId"].IsBsonNull);
        Assert.False(storedReminder.Contains("id"));
    }

    [Fact]
    public async Task AddReminder_IsIdempotentForSameIdAndSameMinute()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb);
        var alice = await server.RegisterAsync("alice");
        var reminderId = Guid.CreateVersion7();
        var reminderTime = ApiTestServer.DefaultStartTime.AddHours(1);
        var task = await alice.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest("Call mom", Reminders: [new CreateTaskReminderRequest(reminderTime, reminderId)]), HttpStatusCode.Created);

        var repeatedId = await alice.Client.PostAsync<TaskItemResponse>($"{TasksPath}/{task.Id}/reminders", new CreateTaskReminderRequest(reminderTime.AddHours(2), reminderId));
        var duplicateMinute = await alice.Client.PostAsync<TaskItemResponse>($"{TasksPath}/{task.Id}/reminders", new CreateTaskReminderRequest(reminderTime.AddSeconds(30)));

        JsonAssert.Equal(task, repeatedId);
        JsonAssert.Equal(task, duplicateMinute);
        Assert.Single((await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{task.Id}")).Reminders);
    }

    [Fact]
    public async Task AddReminder_EnforcesTheLimitPerUserAndAllowsAddingAfterRemoving()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb);
        var alice = await server.RegisterAsync("alice");
        var task = await alice.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest("Busy day", Reminders: [new CreateTaskReminderRequest(ApiTestServer.DefaultStartTime.AddHours(1))]), HttpStatusCode.Created);
        for (var index = 2; index <= InputValidation.MaximumRemindersPerTask; index++) await alice.Client.PostAsync<TaskItemResponse>($"{TasksPath}/{task.Id}/reminders", new CreateTaskReminderRequest(ApiTestServer.DefaultStartTime.AddHours(index)));

        await alice.Client.SendExpectingProblemAsync(HttpMethod.Post, $"{TasksPath}/{task.Id}/reminders", new CreateTaskReminderRequest(ApiTestServer.DefaultStartTime.AddHours(11)), HttpStatusCode.BadRequest);
        var fullTask = await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{task.Id}");
        Assert.Equal(InputValidation.MaximumRemindersPerTask, fullTask.Reminders.Count);

        var removed = await alice.Client.SendAsync<TaskItemResponse>(HttpMethod.Delete, $"{TasksPath}/{task.Id}/reminders/{fullTask.Reminders[0].Id}");
        Assert.Equal(InputValidation.MaximumRemindersPerTask - 1, removed.Reminders.Count);
        var added = await alice.Client.PostAsync<TaskItemResponse>($"{TasksPath}/{task.Id}/reminders", new CreateTaskReminderRequest(ApiTestServer.DefaultStartTime.AddHours(11)));
        Assert.Equal(InputValidation.MaximumRemindersPerTask, added.Reminders.Count);
    }

    [Fact]
    public async Task CreateTask_RejectsTooManyOrDuplicateIdsAndIgnoresDuplicateMinutes()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb);
        var alice = await server.RegisterAsync("alice");
        var start = ApiTestServer.DefaultStartTime;
        var tooMany = Enumerable.Range(1, InputValidation.MaximumRemindersPerTask + 1).Select(index => new CreateTaskReminderRequest(start.AddHours(index))).ToList();
        var reminderId = Guid.CreateVersion7();

        await alice.Client.SendExpectingProblemAsync(HttpMethod.Post, TasksPath, new CreateTaskRequest("Too many", Reminders: tooMany), HttpStatusCode.BadRequest);
        await alice.Client.SendExpectingProblemAsync(HttpMethod.Post, TasksPath, new CreateTaskRequest("Duplicate IDs", Reminders: [new CreateTaskReminderRequest(start.AddHours(1), reminderId), new CreateTaskReminderRequest(start.AddHours(2), reminderId)]), HttpStatusCode.BadRequest);
        var created = await alice.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest("Duplicate minutes", Reminders: [new CreateTaskReminderRequest(start.AddHours(1)), new CreateTaskReminderRequest(start.AddHours(1).AddSeconds(45))]), HttpStatusCode.Created);
        Assert.Single(created.Reminders);
    }

    [Fact]
    public async Task UpdateReminder_ChangesTheTimeAndClearsTheSentStateAndClaim()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb);
        var alice = await server.RegisterAsync("alice");
        var reminderId = Guid.CreateVersion7();
        var originalTime = ApiTestServer.DefaultStartTime.AddHours(1);
        var task = await alice.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest("Call mom", Reminders: [new CreateTaskReminderRequest(originalTime, reminderId)]), HttpStatusCode.Created);
        var reminderFilter = Builders<TaskDocument>.Filter.Eq(stored => stored.Id, task.Id) & Builders<TaskDocument>.Filter.ElemMatch(stored => stored.Reminders, reminder => reminder.Id == reminderId);
        var claimId = Guid.CreateVersion7();
        var update = Builders<TaskDocument>.Update.Set("reminders.$.sentAt", ApiTestServer.DefaultStartTime.UtcDateTime).Set("reminders.$.claimedAt", ApiTestServer.DefaultStartTime.UtcDateTime).Set("reminders.$.claimId", claimId);
        await server.Database.Tasks.UpdateOneAsync(reminderFilter, update, cancellationToken: TestContext.Current.CancellationToken);
        var changedTime = ApiTestServer.DefaultStartTime.AddHours(3);

        var updated = await alice.Client.PatchAsync<TaskItemResponse>($"{TasksPath}/{task.Id}/reminders/{reminderId}", new UpdateTaskReminderRequest { At = changedTime });

        var reminder = Assert.Single(updated.Reminders);
        Assert.Equal(changedTime, reminder.At);
        Assert.Null(reminder.SentAt);
        var stored = await server.FindRawAsync(server.Database.Tasks, task.Id);
        var storedReminder = Assert.Single(stored.Reminders);
        Assert.Equal(changedTime.UtcDateTime, storedReminder.At);
        Assert.Null(storedReminder.SentAt);
        Assert.Null(storedReminder.ClaimedAt);
        Assert.Null(storedReminder.ClaimId);
    }

    [Fact]
    public async Task UpdateAndRemoveReminder_HandleConflictsAndUnknownReminders()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb);
        var alice = await server.RegisterAsync("alice");
        var reminderId = Guid.CreateVersion7();
        var task = await alice.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest("Call mom", Reminders: [new CreateTaskReminderRequest(ApiTestServer.DefaultStartTime.AddHours(1), reminderId)]), HttpStatusCode.Created);
        var path = $"{TasksPath}/{task.Id}/reminders/{reminderId}";
        var updated = await alice.Client.PatchAsync<TaskItemResponse>(path, new UpdateTaskReminderRequest { At = ApiTestServer.DefaultStartTime.AddHours(2) });

        var conflict = await alice.Client.SendExpectingAsync(HttpMethod.Patch, path, new UpdateTaskReminderRequest { At = ApiTestServer.DefaultStartTime.AddHours(3), ExpectedChangeVersion = task.ChangeVersion }, HttpStatusCode.Conflict);
        Assert.Equal(updated.ChangeVersion, ApiClient.DeserializeJson<TaskItemResponse>(conflict).ChangeVersion);
        Assert.Equal(ApiTestServer.DefaultStartTime.AddHours(2), ApiClient.DeserializeJson<TaskItemResponse>(conflict).Reminders[0].At);
        await alice.Client.SendExpectingProblemAsync(HttpMethod.Patch, $"{TasksPath}/{task.Id}/reminders/{Guid.CreateVersion7()}", new UpdateTaskReminderRequest { At = ApiTestServer.DefaultStartTime.AddHours(2) }, HttpStatusCode.NotFound);
        await alice.Client.SendExpectingProblemAsync(HttpMethod.Delete, $"{TasksPath}/{task.Id}/reminders/{Guid.CreateVersion7()}", null, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task OldClientReminderProperty_IsSilentlyIgnored()
    {
        await using var server = await ApiTestServer.StartAsync(mongoDb);
        var alice = await server.RegisterAsync("alice");

        using var response = await alice.Client.SendBytesAsync(HttpMethod.Post, TasksPath, Encoding.UTF8.GetBytes("""{"title":"From an old client","reminder\u0041t":"2031-03-10T13:00:00+00:00"}"""), "application/json");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var task = ApiClient.DeserializeJson<TaskItemResponse>(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Empty(task.Reminders);
        using var patchResponse = await alice.Client.SendBytesAsync(HttpMethod.Patch, $"{TasksPath}/{task.Id}", Encoding.UTF8.GetBytes("""{"reminder\u0041t":"2031-03-10T14:00:00+00:00"}"""), "application/json");
        Assert.Equal(HttpStatusCode.OK, patchResponse.StatusCode);
        Assert.Empty((await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{task.Id}")).Reminders);
    }
}
