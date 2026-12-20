namespace TaskManagement.Application;

/// <summary>
/// Thrown by the persistence layer when a write conflicts with a concurrent
/// modification: the tracked entity no longer exists or its expected state changed.
/// Defined in the application layer so that infrastructure-specific exceptions
/// (e.g. EF Core's DbUpdateConcurrencyException) do not leak into business logic.
/// </summary>
public sealed class TaskConflictException : Exception
{
    public TaskConflictException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
