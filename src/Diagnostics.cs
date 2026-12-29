using System;
using System.Diagnostics.Tracing;

// ETW is opt-in. Never include a password, payload or raw exception message.
[EventSource(Name = "SteamRelay-Desktop")]
sealed class Diagnostics : EventSource
{
    internal static readonly Diagnostics Log = new();

    [Event(1, Level = EventLevel.Warning)]
    public void Failure(string operation, string category) => WriteEvent(1, operation, category);

    [NonEvent]
    internal void Record(string operation, Exception error)
    {
        if (IsEnabled()) Failure(operation, error.GetBaseException().GetType().Name);
    }
}
