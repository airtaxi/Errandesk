using Errandesk.Contracts;
using Errandesk.Server.Data;
using Errandesk.Server.Services;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Errandesk.Server.Notifications;

/// <summary>
/// Sends due task reminders as push notifications to the mobile devices of the user each reminder belongs to, as long as that user can still see the task's list.
/// Each reminder is claimed atomically before sending, so several server instances never send the same reminder twice; claims abandoned for longer than the claim timeout are taken over.
/// </summary>
public sealed class ReminderDispatcher(ErrandeskDatabase database, DeviceService deviceService, IEnumerable<IPushNotificationSender> senders, ChangeVersionGenerator changeVersionGenerator, TaskListAccess taskListAccess, DocumentUpdater documentUpdater, ReminderDispatcherOptions options, TimeProvider timeProvider, ILogger<ReminderDispatcher> logger) : BackgroundService
{
    private readonly Dictionary<string, IPushNotificationSender> _sendersByPlatform = senders.ToDictionary(sender => sender.Platform, StringComparer.Ordinal);

    /// <summary>Claims and handles due reminders one at a time until none is left or the per-check limit is reached. Returns the number of reminders handled.</summary>
    public async Task<int> DispatchDueRemindersAsync(CancellationToken cancellationToken)
    {
        var handledCount = 0;
        while (handledCount < options.MaximumRemindersPerCheck)
        {
            var claim = await ClaimNextAsync(cancellationToken);
            if (claim is null) break;

            await HandleClaimAsync(claim.Value.Task, claim.Value.ReminderId, claim.Value.ClaimId, cancellationToken);
            handledCount++;
        }
        return handledCount;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(options.PollInterval, timeProvider, stoppingToken); }
            catch (OperationCanceledException) { return; }

            try { await DispatchDueRemindersAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception exception) { logger.LogError(exception, "Dispatching reminders failed."); }
        }
    }

    /// <summary>
    /// Finds the earliest due reminder of an open task that is not sent and not claimed (or whose claim is abandoned), and claims it with a conditional update so only one caller wins.
    /// </summary>
    private async Task<(TaskDocument Task, Guid ReminderId, Guid ClaimId)?> ClaimNextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var utcNow = documentUpdater.GetUtcNow();
            var candidate = await FindNextCandidateAsync(utcNow, cancellationToken);
            if (candidate is not { } nextCandidate) return null;

            var claimId = Guid.CreateVersion7();
            var changeVersion = await changeVersionGenerator.NextAsync(cancellationToken);
            var abandonedClaimTime = utcNow - options.ClaimTimeout;
            var reminderFilterBuilder = Builders<TaskReminderDocument>.Filter;
            var reminderFilter = reminderFilterBuilder.Eq(reminder => reminder.Id, nextCandidate.ReminderId) & reminderFilterBuilder.Lte(reminder => reminder.At, utcNow) & reminderFilterBuilder.Eq(reminder => reminder.SentAt, null) & (reminderFilterBuilder.Eq(reminder => reminder.ClaimedAt, null) | reminderFilterBuilder.Lt(reminder => reminder.ClaimedAt, abandonedClaimTime));
            var taskFilter = Builders<TaskDocument>.Filter.Eq(task => task.Id, nextCandidate.TaskId) & Builders<TaskDocument>.Filter.Eq(task => task.IsDeleted, false) & Builders<TaskDocument>.Filter.Eq(task => task.IsCompleted, false) & Builders<TaskDocument>.Filter.ElemMatch(task => task.Reminders, reminderFilter);
            var update = Builders<TaskDocument>.Update.Set("reminders.$.claimedAt", utcNow).Set("reminders.$.claimId", claimId).Set(task => task.UpdatedAt, utcNow).Set(task => task.ChangeVersion, changeVersion);
            var claimedTask = await database.Tasks.FindOneAndUpdateAsync(taskFilter, update, new FindOneAndUpdateOptions<TaskDocument> { ReturnDocument = ReturnDocument.After }, cancellationToken);
            if (claimedTask is null) continue;

            await taskListAccess.NotifyChangedAsync(claimedTask, changeVersion, cancellationToken);
            return (claimedTask, nextCandidate.ReminderId, claimId);
        }
    }

    private async Task<(Guid TaskId, Guid ReminderId)?> FindNextCandidateAsync(DateTime utcNow, CancellationToken cancellationToken)
    {
        var matchStage = new BsonDocument("$match", new BsonDocument
        {
            ["isDeleted"] = false,
            ["isCompleted"] = false,
            ["reminders"] = new BsonDocument("$elemMatch", CreateDueReminderCondition(utcNow)),
        });
        var unwindStage = new BsonDocument("$unwind", "$reminders");
        var elementMatchStage = new BsonDocument("$match", CreateDueReminderCondition(utcNow, "reminders"));
        var sortStage = new BsonDocument("$sort", new BsonDocument("reminders.at", 1));
        var limitStage = new BsonDocument("$limit", 1);
        var projectStage = new BsonDocument("$project", new BsonDocument { ["taskId"] = "$_id", ["reminderId"] = "$reminders._id" });
        BsonDocument[] pipeline = [matchStage, unwindStage, elementMatchStage, sortStage, limitStage, projectStage];
        var candidate = await database.Tasks.Aggregate<BsonDocument>(pipeline, cancellationToken: cancellationToken).FirstOrDefaultAsync(cancellationToken);
        if (candidate is null) return null;
        return (candidate["taskId"].AsBsonBinaryData.ToGuid(GuidRepresentation.Standard), candidate["reminderId"].AsBsonBinaryData.ToGuid(GuidRepresentation.Standard));
    }

    private BsonDocument CreateDueReminderCondition(DateTime utcNow, string? fieldPrefix = null)
    {
        var abandonedClaimTime = utcNow - options.ClaimTimeout;
        var prefix = fieldPrefix is null ? "" : $"{fieldPrefix}.";
        return new BsonDocument
        {
            [$"{prefix}at"] = new BsonDocument("$lte", utcNow),
            [$"{prefix}sentAt"] = BsonNull.Value,
            ["$or"] = new BsonArray
            {
                new BsonDocument($"{prefix}claimedAt", BsonNull.Value),
                new BsonDocument($"{prefix}claimedAt", new BsonDocument("$lt", abandonedClaimTime)),
            },
        };
    }

    /// <summary>
    /// Sends the claimed reminder to every push device of its user, removes devices whose tokens were rejected, and marks the reminder as sent.
    /// A reminder whose user lost access to the task's list is marked as sent without a notification.
    /// When nothing was delivered and a send failed for a transient reason, the claim is kept so the reminder is retried once the claim is abandoned.
    /// </summary>
    private async Task HandleClaimAsync(TaskDocument task, Guid reminderId, Guid claimId, CancellationToken cancellationToken)
    {
        var reminder = task.Reminders.Find(stored => stored.Id == reminderId);
        if (reminder is null) return;

        var utcNow = documentUpdater.GetUtcNow();
        if (utcNow - reminder.At > options.MaximumLateness)
        {
            await MarkSentAsync(task, reminderId, claimId, cancellationToken);
            return;
        }

        var recipientUserId = reminder.UserId;
        if (!await taskListAccess.CanAccessListAsync(recipientUserId, task.ListId, cancellationToken))
        {
            await MarkSentAsync(task, reminderId, claimId, cancellationToken);
            return;
        }

        var language = await database.Users.Find(user => user.Id == recipientUserId).Project(user => user.Language).FirstOrDefaultAsync(cancellationToken) ?? UserLanguages.English;
        var notification = ReminderNotificationText.Create(task.Title, language, task.Id, task.ListId);
        var isAnyDelivered = false;
        var isAnyFailed = false;
        foreach (var device in await deviceService.GetPushDevicesAsync(recipientUserId, cancellationToken))
        {
            if (device.PushToken is not { } pushToken || !_sendersByPlatform.TryGetValue(device.Platform, out var sender)) continue;

            var result = await sender.SendAsync(pushToken, notification, cancellationToken);
            if (result == PushSendResult.Delivered) isAnyDelivered = true;
            else if (result == PushSendResult.InvalidToken) await RemoveDeviceAsync(device, pushToken, cancellationToken);
            else isAnyFailed = true;
        }

        if (isAnyFailed && !isAnyDelivered)
        {
            logger.LogWarning("The reminder {ReminderId} of task {TaskId} could not be sent and will be retried.", reminderId, task.Id);
            return;
        }

        await MarkSentAsync(task, reminderId, claimId, cancellationToken);
    }

    private async Task RemoveDeviceAsync(DeviceDocument device, string pushToken, CancellationToken cancellationToken)
    {
        logger.LogInformation("Removing device {DeviceId} because the push service rejected its token.", device.Id);
        await deviceService.RemoveRejectedPushTokenAsync(device.Id, pushToken, cancellationToken);
    }

    /// <summary>Marks the reminder as sent if it still carries this claim; a reminder changed in the meantime stays due under its new time.</summary>
    private async Task MarkSentAsync(TaskDocument task, Guid reminderId, Guid claimId, CancellationToken cancellationToken)
    {
        var utcNow = documentUpdater.GetUtcNow();
        var changeVersion = await changeVersionGenerator.NextAsync(cancellationToken);
        var reminderFilterBuilder = Builders<TaskReminderDocument>.Filter;
        var reminderFilter = reminderFilterBuilder.Eq(reminder => reminder.Id, reminderId) & reminderFilterBuilder.Eq(reminder => reminder.ClaimId, claimId);
        var filter = Builders<TaskDocument>.Filter.Eq(stored => stored.Id, task.Id) & Builders<TaskDocument>.Filter.ElemMatch(stored => stored.Reminders, reminderFilter);
        var update = Builders<TaskDocument>.Update.Set("reminders.$[reminder].sentAt", utcNow).Set("reminders.$[reminder].claimedAt", (DateTime?)null).Set("reminders.$[reminder].claimId", (Guid?)null).Set(stored => stored.UpdatedAt, utcNow).Set(stored => stored.ChangeVersion, changeVersion);
        var arrayFilter = new BsonDocument
        {
            ["reminder._id"] = new BsonDocument("$eq", new BsonBinaryData(reminderId, GuidRepresentation.Standard)),
            ["reminder.claimId"] = new BsonDocument("$eq", new BsonBinaryData(claimId, GuidRepresentation.Standard)),
        };
        var options = new UpdateOptions { ArrayFilters = [new BsonDocumentArrayFilterDefinition<TaskDocument>(arrayFilter)] };
        var result = await database.Tasks.UpdateOneAsync(filter, update, options, cancellationToken);
        if (result.ModifiedCount == 1) await taskListAccess.NotifyChangedAsync(task, changeVersion, cancellationToken);
    }
}
