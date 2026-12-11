using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace RemoteView.Host;

public sealed class DiscoveryBroadcaster : IDisposable
{
    private const int DiscoveryPort = 5001;
    private const int ControlPort = 5002;
    private static readonly IPAddress MulticastAddress = IPAddress.Parse("239.255.255.250");
    private readonly UdpClient _socket = new(AddressFamily.InterNetwork);
    private readonly IPEndPoint _multicast = new(MulticastAddress, DiscoveryPort);
    private readonly IPEndPoint _broadcast = new(IPAddress.Broadcast, DiscoveryPort);
    private CancellationTokenSource? _cancellation;
    private Task? _task;

    public DiscoveryBroadcaster()
    {
        _socket.EnableBroadcast = true;
    }

    public void Start()
    {
        if (_task is { IsCompleted: false })
        {
            return;
        }

        _cancellation = new CancellationTokenSource();
        _task = Task.Run(() => BroadcastLoopAsync(_cancellation.Token));
    }

    public void Stop()
    {
        _cancellation?.Cancel();
        _task?.Wait(1_000);
        _task = null;
        _cancellation = null;
    }

    private async Task BroadcastLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var payload = Encoding.UTF8.GetBytes(
                    $"RVDISCOVERY|{Environment.MachineName}|{ControlPort}");
                try
                {
                    await _socket.SendAsync(payload, _multicast, cancellationToken);
                }
                catch (SocketException)
                {
                }

                try
                {
                    await _socket.SendAsync(payload, _broadcast, cancellationToken);
                }
                catch (SocketException)
                {
                }

                await SendDirectedBroadcastsAsync(payload, cancellationToken);
                await Task.Delay(1_000, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                await Task.Delay(1_000, cancellationToken);
            }
        }
    }

    private static async Task SendDirectedBroadcastsAsync(
            byte[] payload,
            CancellationToken cancellationToken)
        {
            foreach (var interfaceInfo in GetIPv4Interfaces())
            {
                try
                {
                    using var socket = new UdpClient(AddressFamily.InterNetwork);
                    socket.EnableBroadcast = true;
                    socket.Client.Bind(new IPEndPoint(interfaceInfo.Address, 0));
                    await socket.SendAsync(
                        payload,
                        new IPEndPoint(interfaceInfo.Broadcast, DiscoveryPort),
                        cancellationToken);
                }
                catch (SocketException)
                {
                }
            }
        }

        private static IEnumerable<(IPAddress Address, IPAddress Broadcast)> GetIPv4Interfaces()
        {
            foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (networkInterface.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                foreach (var addressInfo in networkInterface.GetIPProperties().UnicastAddresses)
                {
                    var address = addressInfo.Address;
                    var mask = addressInfo.IPv4Mask;
                    if (address.AddressFamily != AddressFamily.InterNetwork ||
                        mask is null ||
                        mask.Equals(IPAddress.Any))
                    {
                        continue;
                    }

                    var addressBytes = address.GetAddressBytes();
                    var maskBytes = mask.GetAddressBytes();
                    var broadcastBytes = new byte[4];
                    for (var i = 0; i < 4; i++)
                    {
                        broadcastBytes[i] = (byte)(addressBytes[i] | ~maskBytes[i]);
                    }

                    yield return (address, new IPAddress(broadcastBytes));
                }
            }
        }

    public void Dispose()
    {
        Stop();
        _socket.Dispose();
    }
}
