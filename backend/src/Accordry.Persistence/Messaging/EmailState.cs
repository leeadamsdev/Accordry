namespace Accordry.Persistence.Messaging;

public enum EmailState
{
    Queued,
    Sending,
    Accepted,
    Rejected,
    Exhausted,
    Uncertain,
    Superseded,
    Expired,
    Unreadable
}

public enum EmailOutcome
{
    Accepted,
    TemporaryFailure,
    Rejected,
    Uncertain,
    Expired,
    Unreadable
}
