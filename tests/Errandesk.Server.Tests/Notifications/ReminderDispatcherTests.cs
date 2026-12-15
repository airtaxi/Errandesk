using System.Net;
using Errandesk.Contracts;
using Errandesk.Server.Data;
using Errandesk.Server.Notifications;
using Errandesk.Server.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace Errandesk.Server.Tests.Notifications;

public sealed class ReminderDispatcherTests(MongoDbContainerFixture mongoDb)
{
    private const string TasksPath = "/api/tasks";

    private readonly FakePushNotificationSender _androidSender = new(DevicePlatforms.Android);
    private readonly FakePushNotificationSender _iosSender = new(DevicePlatforms.Ios);

    private static DateTimeOffset Now => ApiTestServer.DefaultStartTime;

    [Fact]
    public async Task Dispatch_SendsOnlyDueRemindersToTheMobileDevicesOfTheUser()
    {
        await using var server = await StartServerAsync();
        var alice = await server.RegisterAsync("alice");
        var bob = await server.RegisterInvitedAsync(alice, "bob");
        await RegisterDeviceAsync(alice, DevicePlatforms.Android, "alice-android");
        await RegisterDeviceAsync(alice, DevicePlatforms.Ios, "abcdef");
        await RegisterDeviceAsync(alice, DevicePlatforms.Windows, null);
        await RegisterDeviceAsync(bob, DevicePlatforms.Android, "bob-android");
        var due = await CreateTaskAsync(alice, "Call the dentist", Now.AddMinutes(-1));
        var later = await CreateTaskAsync(alice, "Buy flowers", Now.AddMinutes(10));
        var completed = await CreateTaskAsync(alice, "Done already", Now.AddMinutes(-5));
        await alice.Client.PatchAsync<TaskItemResponse>($"{TasksPath}/{completed.Id}", new UpdateTaskRequest { IsCompleted = true });
        var deleted = await CreateTaskAsync(alice, "Deleted", Now.AddMinutes(-5));
        await alice.Client.DeleteAsync($"{TasksPath}/{deleted.Id}");
        var dispatcher = server.Services.GetRequiredService<ReminderDispatcher>();

        Assert.Equal(1, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));

        var androidDelivery = Assert.Single(_androidSender.Sent);
        Assert.Equal("alice-android", androidDelivery.PushToken);
        Assert.Equal("Call the dentist", androidDelivery.Notification.Title);
        Assert.Equal("It's time for this task.", androidDelivery.Notification.Body);
        Assert.Equal(due.Id.ToString(), androidDelivery.Notification.Data[ReminderNotificationText.TaskIdKey]);
        Assert.Equal(due.ListId.ToString(), androidDelivery.Notification.Data[ReminderNotificationText.ListIdKey]);
        Assert.Equal("abcdef", Assert.Single(_iosSender.Sent).PushToken);
        var stored = await server.FindRawAsync(server.Database.Tasks, due.Id);
        var storedReminder = Assert.Single(stored.Reminders, reminder => reminder.Id == due.Reminders[0].Id);
        Assert.Equal(Now.UtcDateTime, storedReminder.SentAt);
        Assert.Null(storedReminder.ClaimedAt);
        Assert.Null(storedReminder.ClaimId);
        Assert.True(stored.ChangeVersion > due.ChangeVersion);

        server.TimeProvider.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["Call the dentist", "Buy flowers"], _androidSender.Sent.Select(delivery => delivery.Notification.Title));
        var storedLater = await server.FindRawAsync(server.Database.Tasks, later.Id);
        Assert.NotNull(Assert.Single(storedLater.Reminders).SentAt);
        var storedCompleted = await server.FindRawAsync(server.Database.Tasks, completed.Id);
        Assert.Null(Assert.Single(storedCompleted.Reminders).SentAt);
    }

    [Fact]
    public async Task Dispatch_SendsSeveralRemindersOfOneTaskSeparately()
    {
        await using var server = await StartServerAsync();
        var alice = await server.RegisterAsync("alice");
        await RegisterDeviceAsync(alice, DevicePlatforms.Android, "token");
        var firstReminderId = Guid.CreateVersion7();
        var secondReminderId = Guid.CreateVersion7();
        var thirdReminderId = Guid.CreateVersion7();
        var task = await alice.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest("Take medicine", Reminders: [new CreateTaskReminderRequest(Now.AddMinutes(-1), firstReminderId), new CreateTaskReminderRequest(Now.AddMinutes(10), secondReminderId), new CreateTaskReminderRequest(Now.AddMinutes(20), thirdReminderId)]), HttpStatusCode.Created);
        var dispatcher = server.Services.GetRequiredService<ReminderDispatcher>();

        Assert.Equal(1, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
        var afterFirst = await server.FindRawAsync(server.Database.Tasks, task.Id);
        Assert.Equal(Now.UtcDateTime, afterFirst.Reminders.Single(reminder => reminder.Id == firstReminderId).SentAt);
        Assert.Null(afterFirst.Reminders.Single(reminder => reminder.Id == secondReminderId).SentAt);
        Assert.Null(afterFirst.Reminders.Single(reminder => reminder.Id == thirdReminderId).SentAt);
        Assert.Single(_androidSender.Sent);

        server.TimeProvider.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
        var afterSecond = await server.FindRawAsync(server.Database.Tasks, task.Id);
        Assert.Equal(Now.AddMinutes(10).UtcDateTime, afterSecond.Reminders.Single(reminder => reminder.Id == secondReminderId).SentAt);
        Assert.Null(afterSecond.Reminders.Single(reminder => reminder.Id == thirdReminderId).SentAt);
        Assert.Equal(2, _androidSender.Sent.Count);

        server.TimeProvider.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
        var afterThird = await server.FindRawAsync(server.Database.Tasks, task.Id);
        Assert.All(afterThird.Reminders, reminder =>
        {
            Assert.NotNull(reminder.SentAt);
            Assert.Null(reminder.ClaimedAt);
            Assert.Null(reminder.ClaimId);
        });
        Assert.Equal(["Take medicine", "Take medicine", "Take medicine"], _androidSender.Sent.Select(delivery => delivery.Notification.Title));
        Assert.Equal(0, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Dispatch_UsesTheLanguageOfTheUser()
    {
        await using var server = await StartServerAsync();
        var alice = await server.RegisterAsync("alice", language: UserLanguages.Korean);
        await RegisterDeviceAsync(alice, DevicePlatforms.Android, "token");
        await CreateTaskAsync(alice, "우유 사기", Now);

        await server.Services.GetRequiredService<ReminderDispatcher>().DispatchDueRemindersAsync(TestContext.Current.CancellationToken);

        var delivery = Assert.Single(_androidSender.Sent);
        Assert.Equal("우유 사기", delivery.Notification.Title);
        Assert.Equal("할 일을 확인할 시간입니다.", delivery.Notification.Body);
    }

    [Fact]
    public async Task ConcurrentDispatchers_SendEveryReminderExactlyOnce()
    {
        await using var server = await StartServerAsync();
        var alice = await server.RegisterAsync("alice");
        await RegisterDeviceAsync(alice, DevicePlatforms.Android, "token");
        List<(string Title, int ReminderCount)> tasks = [];
        var reminderIndex = 0;
        for (var taskIndex = 0; taskIndex < 10; taskIndex++)
        {
            var reminderCount = taskIndex % 2 == 0 ? 2 : 3;
            var title = $"Reminder {taskIndex}";
            DateTimeOffset[] reminderTimes = [.. Enumerable.Range(0, reminderCount).Select(_ => Now.AddMinutes(-reminderIndex++))];
            var created = await CreateTaskWithRemindersAsync(alice, title, reminderTimes);
            tasks.Add((title, created.Reminders.Count));
        }
        var dispatcher = server.Services.GetRequiredService<ReminderDispatcher>();

        var handledCounts = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken), TestContext.Current.CancellationToken)));

        Assert.Equal(25, handledCounts.Sum());
        Assert.Equal(25, _androidSender.Sent.Count);
        foreach (var (title, reminderCount) in tasks) Assert.Equal(reminderCount, _androidSender.Sent.Count(delivery => delivery.Notification.Title == title));
        Assert.Equal(0, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
        var storedTasks = await server.Database.Tasks.Find(Builders<TaskDocument>.Filter.Empty).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(25, storedTasks.Sum(task => task.Reminders.Count(reminder => reminder.SentAt is not null)));
        Assert.All(storedTasks, task => Assert.All(task.Reminders, reminder =>
        {
            Assert.NotNull(reminder.SentAt);
            Assert.Null(reminder.ClaimedAt);
            Assert.Null(reminder.ClaimId);
        }));
    }

    [Fact]
    public async Task Dispatch_TakesOverAbandonedClaimsOnly()
    {
        await using var server = await StartServerAsync();
        var alice = await server.RegisterAsync("alice");
        await RegisterDeviceAsync(alice, DevicePlatforms.Android, "token");
        var task = await CreateTaskAsync(alice, "Claimed elsewhere", Now.AddMinutes(-1));
        var reminderId = task.Reminders[0].Id;
        var abandonedClaimFilter = Builders<TaskDocument>.Filter.Eq(stored => stored.Id, task.Id) & Builders<TaskDocument>.Filter.ElemMatch(stored => stored.Reminders, reminder => reminder.Id == reminderId);
        var update = Builders<TaskDocument>.Update.Set("reminders.$.claimedAt", Now.UtcDateTime.AddSeconds(-30)).Set("reminders.$.claimId", Guid.CreateVersion7());
        await server.Database.Tasks.UpdateOneAsync(abandonedClaimFilter, update, cancellationToken: TestContext.Current.CancellationToken);
        var dispatcher = server.Services.GetRequiredService<ReminderDispatcher>();

        Assert.Equal(0, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
        server.TimeProvider.Advance(TimeSpan.FromSeconds(80));
        Assert.Equal(0, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
        server.TimeProvider.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(1, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));

        Assert.Single(_androidSender.Sent);
        var storedReminder = Assert.Single((await server.FindRawAsync(server.Database.Tasks, task.Id)).Reminders);
        Assert.NotNull(storedReminder.SentAt);
        Assert.Null(storedReminder.ClaimedAt);
        Assert.Null(storedReminder.ClaimId);
    }

    [Fact]
    public async Task Dispatch_RemovesDevicesWithRejectedTokens()
    {
        await using var server = await StartServerAsync();
        var alice = await server.RegisterAsync("alice");
        var staleAndroid = await RegisterDeviceAsync(alice, DevicePlatforms.Android, "stale-token");
        var validAndroid = await RegisterDeviceAsync(alice, DevicePlatforms.Android, "valid-token");
        var staleIphone = await RegisterDeviceAsync(alice, DevicePlatforms.Ios, "0bad");
        _androidSender.GetResult = token => token == "stale-token" ? PushSendResult.InvalidToken : PushSendResult.Delivered;
        _iosSender.GetResult = _ => PushSendResult.InvalidToken;
        var task = await CreateTaskAsync(alice, "Check mail", Now);

        await server.Services.GetRequiredService<ReminderDispatcher>().DispatchDueRemindersAsync(TestContext.Current.CancellationToken);

        var remainingDevices = await alice.Client.GetAsync<IReadOnlyList<DeviceResponse>>("/api/devices");
        Assert.Equal([validAndroid.Id], remainingDevices.Select(device => device.Id));
        Assert.DoesNotContain(remainingDevices, device => device.Id == staleAndroid.Id || device.Id == staleIphone.Id);
        Assert.NotNull(Assert.Single((await server.FindRawAsync(server.Database.Tasks, task.Id)).Reminders).SentAt);
    }

    [Fact]
    public async Task Dispatch_RetriesAfterTheClaimTimeoutWhenNothingWasDelivered()
    {
        await using var server = await StartServerAsync();
        var alice = await server.RegisterAsync("alice");
        await RegisterDeviceAsync(alice, DevicePlatforms.Android, "token");
        _androidSender.GetResult = _ => PushSendResult.Failed;
        var task = await CreateTaskAsync(alice, "Flaky", Now);
        var dispatcher = server.Services.GetRequiredService<ReminderDispatcher>();

        await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken);
        var afterFailure = Assert.Single((await server.FindRawAsync(server.Database.Tasks, task.Id)).Reminders);
        Assert.Null(afterFailure.SentAt);
        Assert.NotNull(afterFailure.ClaimId);
        Assert.Equal(0, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));

        _androidSender.GetResult = _ => PushSendResult.Delivered;
        server.TimeProvider.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(1, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, _androidSender.Sent.Count);
        var retried = Assert.Single((await server.FindRawAsync(server.Database.Tasks, task.Id)).Reminders);
        Assert.NotNull(retried.SentAt);
        Assert.Null(retried.ClaimedAt);
        Assert.Null(retried.ClaimId);
    }

    [Fact]
    public async Task Dispatch_SkipsRemindersThatAreMoreThanADayLateAndSendsChangedRemindersAgain()
    {
        await using var server = await StartServerAsync();
        var alice = await server.RegisterAsync("alice");
        await RegisterDeviceAsync(alice, DevicePlatforms.Android, "token");
        var stale = await CreateTaskAsync(alice, "Long ago", Now.AddHours(-25));
        var reminderId = stale.Reminders[0].Id;
        var dispatcher = server.Services.GetRequiredService<ReminderDispatcher>();

        Assert.Equal(1, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
        Assert.Empty(_androidSender.Sent);
        Assert.NotNull(Assert.Single((await server.FindRawAsync(server.Database.Tasks, stale.Id)).Reminders).SentAt);

        await alice.Client.PatchAsync<TaskItemResponse>($"{TasksPath}/{stale.Id}/reminders/{reminderId}", new UpdateTaskReminderRequest { At = Now.AddMinutes(5) });
        server.TimeProvider.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, await dispatcher.DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Long ago", Assert.Single(_androidSender.Sent).Notification.Title);
        Assert.NotNull(Assert.Single((await server.FindRawAsync(server.Database.Tasks, stale.Id)).Reminders).SentAt);
    }

    [Fact]
    public async Task Dispatch_DoesNotMarkAReminderChangedWhileItWasBeingSent()
    {
        await using var server = await StartServerAsync();
        var alice = await server.RegisterAsync("alice");
        await RegisterDeviceAsync(alice, DevicePlatforms.Android, "token");
        var task = await CreateTaskAsync(alice, "Moving target", Now);
        var reminderId = task.Reminders[0].Id;
        var newReminderTime = Now.AddHours(1);
        _androidSender.WhileSending = () => alice.Client.PatchAsync<TaskItemResponse>($"{TasksPath}/{task.Id}/reminders/{reminderId}", new UpdateTaskReminderRequest { At = newReminderTime });

        await server.Services.GetRequiredService<ReminderDispatcher>().DispatchDueRemindersAsync(TestContext.Current.CancellationToken);

        var storedReminder = Assert.Single((await server.FindRawAsync(server.Database.Tasks, task.Id)).Reminders);
        Assert.Equal(newReminderTime.UtcDateTime, storedReminder.At);
        Assert.Null(storedReminder.SentAt);
        Assert.Null(storedReminder.ClaimedAt);
        Assert.Null(storedReminder.ClaimId);
    }

    private Task<ApiTestServer> StartServerAsync() => ApiTestServer.StartAsync(mongoDb, configureServices: services =>
    {
        services.AddSingleton(new ReminderDispatcherOptions { PollInterval = Timeout.InfiniteTimeSpan });
        services.AddSingleton<IPushNotificationSender>(_androidSender);
        services.AddSingleton<IPushNotificationSender>(_iosSender);
    });

    private static Task<DeviceResponse> RegisterDeviceAsync(TestUser user, string platform, string? pushToken) => user.Client.PostAsync<DeviceResponse>("/api/devices", new RegisterDeviceRequest(Guid.CreateVersion7(), platform, $"{platform} device", pushToken), HttpStatusCode.Created);

    private static Task<TaskItemResponse> CreateTaskAsync(TestUser user, string title, DateTimeOffset reminderTime) => CreateTaskWithRemindersAsync(user, title, [reminderTime]);

    private static Task<TaskItemResponse> CreateTaskWithRemindersAsync(TestUser user, string title, IReadOnlyList<DateTimeOffset> reminderTimes) => user.Client.PostAsync<TaskItemResponse>(TasksPath, new CreateTaskRequest(title, Reminders: [.. reminderTimes.Select(reminderTime => new CreateTaskReminderRequest(reminderTime))]), HttpStatusCode.Created);
}
