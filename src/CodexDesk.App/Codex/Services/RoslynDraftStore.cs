namespace CodexDesk.Services;

public sealed class RoslynDraftStore
{
    public string? Source { get; private set; }
    public long Revision { get; private set; }
    public event Action? Changed;

    public void Publish(string source)
    {
        Source = source;
        Revision++;
        Changed?.Invoke();
    }
}
