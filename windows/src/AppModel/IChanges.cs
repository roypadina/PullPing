namespace PullPing;

/// <summary>Something a screen shows. Raised at most once per turn of the message loop, on the app's thread, after any change.</summary>
internal interface IChanges
{
    event Action? Changed;
}
