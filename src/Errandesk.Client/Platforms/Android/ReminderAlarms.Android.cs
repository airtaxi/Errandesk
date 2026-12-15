using Android.App;
using Android.Content;
using Errandesk.Client.Models;

namespace Errandesk.Client.Droid;

/// <summary>
/// Sets and cancels the alarms that post reminder notifications. Each reminder has one alarm, identified by the reminder ID in the intent data.
/// </summary>
public static class ReminderAlarms
{
    private const string AlarmAction = "errandesk.intent.action.REMINDER";
    private const string TitleExtra = "title";
    private const string TextExtra = "text";
    private const string DueAtExtra = "dueAt";

    /// <summary>
    /// Sets the alarm of <paramref name="reminder"/>, replacing an earlier alarm of the same reminder.
    /// Uses an exact alarm when the app may set one, and an alarm that the system may defer slightly otherwise.
    /// </summary>
    public static void Set(Context context, ReminderNotification reminder)
    {
        if (context.GetSystemService(Context.AlarmService) is not AlarmManager alarmManager) return;

        var intent = CreateIntent(context, reminder.ReminderId);
        intent.PutExtra(ReminderNotifications.TaskIdExtra, reminder.TaskId.ToString());
        intent.PutExtra(ReminderNotifications.ListIdExtra, reminder.ListId.ToString());
        intent.PutExtra(ReminderNotifications.ReminderIdExtra, reminder.ReminderId.ToString());
        intent.PutExtra(TitleExtra, reminder.Title);
        intent.PutExtra(TextExtra, reminder.Text);
        intent.PutExtra(DueAtExtra, reminder.At.ToUnixTimeMilliseconds());
        var pendingIntent = PendingIntent.GetBroadcast(context, GetRequestCode(reminder.ReminderId), intent, PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);
        if (pendingIntent is null) return;

        var triggerAtMilliseconds = reminder.At.ToUnixTimeMilliseconds();
        try
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(31) || alarmManager.CanScheduleExactAlarms()) alarmManager.SetExactAndAllowWhileIdle(AlarmType.RtcWakeup, triggerAtMilliseconds, pendingIntent);
            else alarmManager.SetAndAllowWhileIdle(AlarmType.RtcWakeup, triggerAtMilliseconds, pendingIntent);
        }
        catch (Java.Lang.SecurityException) { alarmManager.SetAndAllowWhileIdle(AlarmType.RtcWakeup, triggerAtMilliseconds, pendingIntent); }
    }

    public static void Cancel(Context context, Guid reminderId)
    {
        var pendingIntent = PendingIntent.GetBroadcast(context, GetRequestCode(reminderId), CreateIntent(context, reminderId), PendingIntentFlags.NoCreate | PendingIntentFlags.Immutable);
        if (pendingIntent is null) return;

        if (context.GetSystemService(Context.AlarmService) is AlarmManager alarmManager) alarmManager.Cancel(pendingIntent);
        pendingIntent.Cancel();
    }

    /// <summary>
    /// Cancels the task-keyed alarm for <paramref name="taskId"/>.
    /// </summary>
    public static void CancelLegacyTaskAlarm(Context context, Guid taskId)
    {
        var pendingIntent = PendingIntent.GetBroadcast(context, 0, CreateLegacyTaskIntent(context, taskId), PendingIntentFlags.NoCreate | PendingIntentFlags.Immutable);
        if (pendingIntent is null) return;

        if (context.GetSystemService(Context.AlarmService) is AlarmManager alarmManager) alarmManager.Cancel(pendingIntent);
        pendingIntent.Cancel();
    }

    /// <summary>
    /// Reads the reminder an alarm intent carries.
    /// </summary>
    public static bool TryReadReminder(Intent intent, out ReminderNotification reminder)
    {
        reminder = null!;
        if (intent.Action != AlarmAction || !ReminderNotifications.TryReadTarget(intent, out var target)) return false;

        var reminderId = Guid.TryParse(intent.GetStringExtra(ReminderNotifications.ReminderIdExtra), out var parsedReminderId) ? parsedReminderId : Guid.Empty;
        var dueAt = DateTimeOffset.FromUnixTimeMilliseconds(intent.GetLongExtra(DueAtExtra, 0));
        reminder = new ReminderNotification(target.TaskId, target.ListId ?? Guid.Empty, reminderId, intent.GetStringExtra(TitleExtra) ?? string.Empty, intent.GetStringExtra(TextExtra) ?? string.Empty, dueAt);
        return true;
    }

    private static Intent CreateIntent(Context context, Guid reminderId)
    {
        var intent = new Intent(context, typeof(ReminderAlarmReceiver));
        intent.SetAction(AlarmAction);
        intent.SetData(global::Android.Net.Uri.Parse($"errandesk-reminder://reminder/{reminderId:N}"));
        return intent;
    }

    private static Intent CreateLegacyTaskIntent(Context context, Guid taskId)
    {
        var intent = new Intent(context, typeof(ReminderAlarmReceiver));
        intent.SetAction(AlarmAction);
        intent.SetData(global::Android.Net.Uri.Parse($"errandesk-reminder://task/{taskId:N}"));
        return intent;
    }

    private static int GetRequestCode(Guid reminderId) => reminderId.GetHashCode();
}
