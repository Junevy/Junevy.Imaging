namespace Junevy.Imaging.Editing;

/// <summary>UI-owned lifetime boundary. A completed worker may apply only while
/// its captured session is still current. Closing cancels but never frees worker-owned buffers.</summary>
public sealed class EditWorkSession : IDisposable
{
    private readonly CancellationTokenSource cancellation = new();
    public CancellationToken Token { get; }
    public bool IsClosed { get; private set; }
    public EditWorkSession() => Token = cancellation.Token;
    public void Cancel() => cancellation.Cancel();
    public void Dispose()
    {
        if (IsClosed) return;
        // Cancellation may still be observed or registered by an in-flight worker.
        // The source is collected with this closed session after that task completes.
        IsClosed = true; cancellation.Cancel();
    }
}
