using System.Net;
using Errandesk.Contracts;
using Errandesk.Server.Notifications;
using Errandesk.Server.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using static Errandesk.Server.Tests.Sharing.SharingTestHelpers;

namespace Errandesk.Server.Tests.Sharing;

public sealed class SharedListReminderTests(MongoDbContainerFixture mongoDb)
{
    private readonly FakePushNotificationSender _androidSender = new(DevicePlatforms.Android);

    private static DateTimeOffset Now => ApiTestServer.DefaultStartTime;

    [Fact]
    public async Task Reminders_InSharedLists_ArePersonalAndNotifyOnlyTheirOwner()
    {
        await using var server = await StartServerAsync();
        var alice = await server.RegisterAsync("alice");
        var bob = await server.RegisterInvitedAsync(alice, "bob");
        await RegisterDeviceAsync(alice, "alice-phone");
        await RegisterDeviceAsync(bob, "bob-phone");
        var list = await CreateListAsync(alice, "Household");
        await ShareAsync(alice, list.Id, "bob");
        var trash = await CreateTaskAsync(alice, list.Id, "Take out the trash");
        var plants = await CreateTaskAsync(alice, list.Id, "Water the plants");

        var bobsReminder = await bob.Client.PostAsync<TaskItemResponse>($"{TasksPath}/{trash.Id}/reminders", new CreateTaskReminderRequest(Now.AddMinutes(-1)));
        var alicesReminder = await alice.Client.PostAsync<TaskItemResponse>($"{TasksPath}/{plants.Id}/reminders", new CreateTaskReminderRequest(Now.AddMinutes(-1)));
        var bobsReminderId = Assert.Single(bobsReminder.Reminders).Id;
        var alicesReminderId = Assert.Single(alicesReminder.Reminders).Id;
        Assert.Empty((await alice.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{trash.Id}")).Reminders);
        Assert.Equal(bobsReminderId, Assert.Single((await bob.Client.GetAsync<TaskItemResponse>($"{TasksPath}/{trash.Id}")).Reminders).Id);
        await bob.Client.SendExpectingProblemAsync(HttpMethod.Patch, $"{TasksPath}/{plants.Id}/reminders/{alicesReminderId}", new UpdateTaskReminderRequest { At = Now.AddHours(1) }, HttpStatusCode.NotFound);
        await bob.Client.SendExpectingProblemAsync(HttpMethod.Delete, $"{TasksPath}/{plants.Id}/reminders/{alicesReminderId}", null, HttpStatusCode.NotFound);

        Assert.Equal(2, await server.Services.GetRequiredService<ReminderDispatcher>().DispatchDueRemindersAsync(TestContext.Current.CancellationToken));

        var deliveries = _androidSender.Sent.ToDictionary(delivery => delivery.Notification.Title, delivery => delivery.PushToken);
        Assert.Equal(2, deliveries.Count);
        Assert.Equal("bob-phone", deliveries["Take out the trash"]);
        Assert.Equal("alice-phone", deliveries["Water the plants"]);
    }

    [Fact]
    public async Task Reminders_OfAUserWhoLostAccess_AreNotSent()
    {
        await using var server = await StartServerAsync();
        var alice = await server.RegisterAsync("alice");
        var bob = await server.RegisterInvitedAsync(alice, "bob");
        await RegisterDeviceAsync(alice, "alice-phone");
        await RegisterDeviceAsync(bob, "bob-phone");
        var list = await CreateListAsync(alice, "Household");
        await ShareAsync(alice, list.Id, "bob");
        var task = await CreateTaskAsync(alice, list.Id, "Pay the bills");
        var reminder = await bob.Client.PostAsync<TaskItemResponse>($"{TasksPath}/{task.Id}/reminders", new CreateTaskReminderRequest(Now.AddMinutes(5)));
        var reminderId = Assert.Single(reminder.Reminders).Id;

        await RemoveMemberAsync(bob, list.Id, bob.Id);
        server.TimeProvider.Advance(TimeSpan.FromMinutes(6));

        Assert.Equal(1, await server.Services.GetRequiredService<ReminderDispatcher>().DispatchDueRemindersAsync(TestContext.Current.CancellationToken));
        Assert.Empty(_androidSender.Sent);
        var stored = await server.FindRawAsync(server.Database.Tasks, task.Id);
        Assert.NotNull(stored.Reminders.Single(storedReminder => storedReminder.Id == reminderId).SentAt);
    }

    private Task<ApiTestServer> StartServerAsync() => ApiTestServer.StartAsync(mongoDb, configureServices: services =>
    {
        services.AddSingleton(new ReminderDispatcherOptions { PollInterval = Timeout.InfiniteTimeSpan });
        services.AddSingleton<IPushNotificationSender>(_androidSender);
    });

    private static Task<DeviceResponse> RegisterDeviceAsync(TestUser user, string pushToken) => user.Client.PostAsync<DeviceResponse>("/api/devices", new RegisterDeviceRequest(Guid.CreateVersion7(), DevicePlatforms.Android, "Phone", pushToken), HttpStatusCode.Created);
}
