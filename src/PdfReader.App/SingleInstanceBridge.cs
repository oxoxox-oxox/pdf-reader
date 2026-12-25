using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace PdfReader.App;

/// <summary>
/// Ensures launching a second PDF from Windows Explorer forwards the file path
/// to the already-running instance and opens it as a new tab.
/// </summary>
public sealed class SingleInstanceBridge : IDisposable
{
    private const string MutexName = "Local\\PdfReader_SingleInstance_v1";
    private const string PipeName = "PdfReader_IPC_v1";

    private Mutex? _mutex;
    private CancellationTokenSource? _cts;
    private bool _isPrimary;

    public bool IsPrimaryInstance => _isPrimary;

    public bool TryAcquirePrimary()
    {
        try
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
            _isPrimary = createdNew;
            return createdNew;
        }
        catch
        {
            _isPrimary = true;
            return true;
        }
    }

    public static bool TrySendArgsToPrimary(string[] args)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(timeout: 1200);
            var payload = JsonSerializer.Serialize(args);
            var bytes = Encoding.UTF8.GetBytes(payload);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void StartListening(Action<string[]> onFilesReceived)
    {
        if (!_isPrimary)
            return;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        maxNumberOfServerInstances: 4,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var json = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        var args = JsonSerializer.Deserialize<string[]>(json);
                        if (args != null)
                            onFilesReceived(args);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(150, ct).ConfigureAwait(false);
                }
            }
        }, ct);
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        if (_mutex != null)
        {
            if (_isPrimary)
            {
                try { _mutex.ReleaseMutex(); } catch { }
            }
            _mutex.Dispose();
            _mutex = null;
        }
    }
}
