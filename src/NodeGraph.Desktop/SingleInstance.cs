using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace NodeGraph.Desktop;

/// <summary>
/// Keeps one NodeGraph per data folder. Two would both fire every schedule, so opening NodeGraph again (from the Start
/// menu, a dock, or a file manager) asks the running one to show its window and exits. That's also how to get the
/// window back on desktops that don't show tray icons.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly FileStream _lock;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _stop = new();

    private SingleInstance(FileStream lockFile, string pipeName)
    {
        _lock = lockFile;
        _pipeName = pipeName;
    }

    /// <summary>Asked to show the window by a second launch. Raised on a background thread.</summary>
    public event Action? Activated;

    /// <summary>
    /// Becomes the one NodeGraph for <paramref name="dataPath"/>, or, when another already is, tells it to show its
    /// window and returns null.
    /// </summary>
    public static SingleInstance? TryStart(string dataPath)
    {
        Directory.CreateDirectory(dataPath);
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataPath).ToLowerInvariant())))[..16];
        var pipeName = $"nodegraph-{key}";
        try
        {
            // An exclusive lock (an advisory flock on Linux and macOS), released by the OS if NodeGraph crashes.
            var lockFile = new FileStream(Path.Combine(dataPath, ".nodegraph-app.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var instance = new SingleInstance(lockFile, pipeName);
            _ = instance.ListenAsync();
            return instance;
        }
        catch (IOException)
        {
            Activate(pipeName);
            return null;
        }
    }

    private static void Activate(string pipeName)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            client.Connect(TimeSpan.FromSeconds(3));
            client.WriteByte(1);
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            // The other NodeGraph is starting or stopping; nothing more to do.
        }
    }

    private async Task ListenAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(_pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(_stop.Token);
                if (server.ReadByte() == 1)
                {
                    Activated?.Invoke();
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (IOException)
            {
                await Task.Delay(500);
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _lock.Dispose();
    }
}
