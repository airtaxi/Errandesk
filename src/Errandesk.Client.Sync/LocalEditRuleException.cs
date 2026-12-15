namespace Errandesk.Client.Sync;

/// <summary>
/// A change violates a rule the server enforces, such as the maximum number of reminders or the supported reminder years.
/// </summary>
public sealed class LocalEditRuleException(LocalEditRuleFailure failure, string message) : Exception(message)
{
    /// <summary>The rule that rejected the change.</summary>
    public LocalEditRuleFailure Failure { get; } = failure;
}
