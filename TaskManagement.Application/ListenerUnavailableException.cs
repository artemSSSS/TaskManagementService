namespace TaskManagement.Application;

/// <summary>
/// Thrown when the synchronous call to the listener service fails: the listener is
/// unreachable or answers with an error. Surfaced as a separate type so that the API
/// can map it to 503 and no transport-specific exception leaks into the business logic.
/// </summary>
public sealed class ListenerUnavailableException : Exception
{
    public ListenerUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
