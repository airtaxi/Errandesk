namespace Errandesk.Client.Sync;

/// <summary>
/// The local edit rule that rejects a change.
/// </summary>
public enum LocalEditRuleFailure
{
    /// <summary>The task already has the maximum number of reminders.</summary>
    ReminderLimitReached,

    /// <summary>The reminder time is outside the supported years.</summary>
    ReminderTimeOutOfRange,
}
