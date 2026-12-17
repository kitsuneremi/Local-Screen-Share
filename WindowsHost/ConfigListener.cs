using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RemoteView.Host;

public sealed class ConfigListener : IDisposable
{
    private const int ControlPort = 5002;
    private static readonly TimeSpan ClientHeartbeatTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ClientHeartbeatSweepInterval = TimeSpan.FromSeconds(1);
    private readonly Action<int, int, int> _onConfig;
    private readonly Action _onDisconnect;
    private readonly Action<IPAddress, bool> _onConnectionChanged;
    private readonly Action<int, int> _onStreamSettings;
    private readonly UdpClient _socket = new(AddressFamily.InterNetwork);
    private readonly Dictionary<IPAddress, long> _connectedClients = new();
    private readonly Dictionary<IPAddress, string> _lastConfigRequestIds = new();
    private readonly object _connectedClientsLock = new();
    private CancellationTokenSource? _cancellation;
    private Task? _task;
    private Task? _heartbeatTask;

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
        _heartbeatTask = Task.Run(() => MonitorClientHeartbeatsAsync(_cancellation.Token));
    }

    public void Stop()
    {
        _cancellation?.Cancel();
        _socket.Close();
        _task?.Wait(1_000);
        _heartbeatTask?.Wait(1_000);
        _task = null;
        _heartbeatTask = null;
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
                    if (result.RemoteEndPoint is IPEndPoint disconnectEndpoint)
                    {
                        bool removed;
                        bool noClients;
                        lock (_connectedClientsLock)
                        {
                            removed = _connectedClients.Remove(disconnectEndpoint.Address);
                            _lastConfigRequestIds.Remove(disconnectEndpoint.Address);
                            noClients = _connectedClients.Count == 0;
                        }
                        if (removed)
                        {
                            _onConnectionChanged(disconnectEndpoint.Address, false);
                            if (noClients)
                            {
                                _onDisconnect();
                            }
                        }
                    }
                    continue;
                }

                if (parts.Length == 1 &&
                    parts[0] == "RVHEARTBEAT" &&
                    result.RemoteEndPoint is IPEndPoint heartbeatEndpoint)
                {
                    lock (_connectedClientsLock)
                    {
                        if (_connectedClients.ContainsKey(heartbeatEndpoint.Address))
                        {
                            _connectedClients[heartbeatEndpoint.Address] = Environment.TickCount64;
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

                if ((parts.Length != 4 && parts.Length != 5) ||
                    parts[0] != "RVCONFIG" ||
                    (parts.Length == 5 &&
                        !Guid.TryParseExact(parts[4], "N", out _)))
                {
                    continue;
                }
                if (!int.TryParse(parts[1], out var width) ||
                    !int.TryParse(parts[2], out var height) ||
                    !int.TryParse(parts[3], out var fps) ||
                    width is < 640 or > 7680 ||
                    height is < 480 or > 4320 ||
                    fps is < 30 or > 240)
                {
                    continue;
                }

                if (result.RemoteEndPoint is IPEndPoint endpoint)
                {
                    var requestId = parts.Length == 5 ? parts[4] : null;
                    bool isNewClient;
                    bool isDuplicateRequest;
                    lock (_connectedClientsLock)
                    {
                        isDuplicateRequest = requestId is not null &&
                            _lastConfigRequestIds.TryGetValue(
                                endpoint.Address,
                                out var previousId) &&
                            previousId == requestId;
                        isNewClient = !_connectedClients.ContainsKey(endpoint.Address);
                        _connectedClients[endpoint.Address] = Environment.TickCount64;
                        if (requestId is not null && !isDuplicateRequest)
                        {
                            _lastConfigRequestIds[endpoint.Address] = requestId;
                        }
                    }
                    if (!isDuplicateRequest)
                    {
                        if (isNewClient)
                        {
                            _onConnectionChanged(endpoint.Address, true);
                        }
                        _onConfig(width, height, fps);
                    }
                    if (requestId is not null)
                    {
                        await SendConfigAcknowledgementAsync(
                            endpoint,
                            requestId,
                            cancellationToken);
                    }
                    continue;
                }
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

    private async Task SendConfigAcknowledgementAsync(
        IPEndPoint endpoint,
        string requestId,
        CancellationToken cancellationToken)
    {
        var response = Encoding.UTF8.GetBytes($"RVCONFIGACK|{requestId}");
        await _socket.SendAsync(response, endpoint, cancellationToken);
    }

    private async Task MonitorClientHeartbeatsAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(ClientHeartbeatSweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var expirationTimestamp =
                    Environment.TickCount64 - (long)ClientHeartbeatTimeout.TotalMilliseconds;
                IPAddress[] expiredClients;
                bool noClients;
                lock (_connectedClientsLock)
                {
                    expiredClients = _connectedClients
                        .Where(client => client.Value < expirationTimestamp)
                        .Select(client => client.Key)
                        .ToArray();
                    foreach (var address in expiredClients)
                    {
                        _connectedClients.Remove(address);
                        _lastConfigRequestIds.Remove(address);
                    }
                    noClients = _connectedClients.Count == 0;
                }

                foreach (var address in expiredClients)
                {
                    _onConnectionChanged(address, false);
                }
                if (expiredClients.Length > 0 && noClients)
                {
                    _onDisconnect();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
