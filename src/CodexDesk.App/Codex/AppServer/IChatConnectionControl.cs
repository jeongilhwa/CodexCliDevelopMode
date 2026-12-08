namespace CodexDesk.AppServer;

/// <summary>Disconnects an idle transport while leaving the client available for a subsequent start.</summary>
public interface IChatConnectionControl
{
    Task DisconnectAsync();
}
