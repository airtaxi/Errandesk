namespace Errandesk.Server.Data;

/// <summary>
/// A reminder embedded in a <see cref="TaskDocument"/>. Each reminder belongs to one user.
/// </summary>
public sealed class TaskReminderDocument
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    /// <summary>When the reminder is due, in UTC.</summary>
    public DateTime At { get; set; }

    /// <summary>When the reminder was sent; a sent reminder is not sent again unless its time changes.</summary>
    public DateTime? SentAt { get; set; }

    /// <summary>When a dispatcher claimed the reminder for sending.</summary>
    public DateTime? ClaimedAt { get; set; }

    /// <summary>Identifies the claim, so only the claiming dispatcher marks the reminder as sent.</summary>
    public Guid? ClaimId { get; set; }
}
