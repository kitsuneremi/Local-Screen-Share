using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RemoteView.Host;

public sealed class ConfigListener : IDisposable
{
    private const int ControlPort = 5002;
    private readonly Action<int, int, int> _onConfig;
    private readonly Action _onDisconnect;
    private readonly Action<IPAddress, bool> _onConnectionChanged;
    private readonly Action<int, int> _onStreamSettings;
    private readonly UdpClient _socket = new(AddressFamily.InterNetwork);
    private readonly HashSet<IPAddress> _connectedClients = new();
    private CancellationTokenSource? _cancellation;
    private Task? _task;

    public ConfigListener(
        Action<int, int, int> onConfig,
        Action onDisconnect,
        Action<IPAddress, bool> onConnectionChanged,
        Action<int, int> onStreamSettings)
    {
        _onConfig = onConfig;
        _onDisconnect = onDisconnect;
        _onConnectionChanged = onConnectionChanged;
        _onStreamSettings = onStreamSettings;
    }

    public void Start()
    {
        if (_task is { IsCompleted: false })
        {
            return;
        }

        _socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _socket.Client.Bind(new IPEndPoint(IPAddress.Any, ControlPort));
        _cancellation = new CancellationTokenSource();
        _task = Task.Run(() => ReceiveLoopAsync(_cancellation.Token));
    }

    public void Stop()
    {
        _cancellation?.Cancel();
        _socket.Close();
        _task?.Wait(1_000);
        _task = null;
        _cancellation = null;
    }

    private async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var result = await _socket.ReceiveAsync(cancellationToken);
                var message = Encoding.UTF8.GetString(result.Buffer);
                var parts = message.Split('|');
                if (parts.Length == 1 && parts[0] == "RVDISCONNECT")
                {
                    if (result.RemoteEndPoint is IPEndPoint disconnectEndpoint &&
                        _connectedClients.Remove(disconnectEndpoint.Address))
                    {
                        _onConnectionChanged(disconnectEndpoint.Address, false);
                        if (_connectedClients.Count == 0)
                        {
                            _onDisconnect();
                        }
                    }
                    continue;
                }

                if (parts.Length == 3 &&
                    parts[0] == "RVSTREAM" &&
                    int.TryParse(parts[1], out var quality) &&
                    int.TryParse(parts[2], out var bandwidthLimitMbps) &&
                    quality is >= 0 and <= 100 &&
                    bandwidthLimitMbps is 0 or 5 or 15)
                {
                    _onStreamSettings(quality, bandwidthLimitMbps);
                    continue;
                }

                if (parts.Length == 2 &&
                    parts[0] == "RVDISCOVER" &&
                    int.TryParse(parts[1], out var discoveryPort) &&
                    discoveryPort is >= 1024 and <= 65535)
                {
                    var response = Encoding.UTF8.GetBytes(
                        $"RVDISCOVERY|{Environment.MachineName}|{ControlPort}");
                    await _socket.SendAsync(
                        response,
                        new IPEndPoint(result.RemoteEndPoint.Address, discoveryPort),
                        cancellationToken);
                    continue;
                }

                if (parts.Length != 4 ||
                    parts[0] != "RVCONFIG" ||
                    !int.TryParse(parts[1], out var width) ||
                    !int.TryParse(parts[2], out var height) ||
                    !int.TryParse(parts[3], out var fps) ||
                    width is < 640 or > 7680 ||
                    height is < 480 or > 4320 ||
                    fps is < 30 or > 240)
                {
                    continue;
                }

                if (result.RemoteEndPoint is IPEndPoint endpoint &&
                    _connectedClients.Add(endpoint.Address))
                {
                    _onConnectionChanged(endpoint.Address, true);
                }
                _onConfig(width, height, fps);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
