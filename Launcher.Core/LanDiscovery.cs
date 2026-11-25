using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Campfire;

public sealed record LanRoom(string Name, ServerEndpoint Endpoint)
{
    public string Display => $"{Name}   ·   {Endpoint}";
}

public static class LanDiscovery
{
    private static readonly IPAddress Group = IPAddress.Parse("224.0.2.60");
    private const int DiscoveryPort = 4445;

    public static async Task<IReadOnlyList<LanRoom>> DiscoverAsync(TimeSpan duration, CancellationToken token)
    {
        using var timeLimit = new CancellationTokenSource(duration);
        using var receive = CancellationTokenSource.CreateLinkedTokenSource(token, timeLimit.Token);
        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.Client.ExclusiveAddressUse = false;
        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        client.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
        client.JoinMulticastGroup(Group);

        var rooms = new Dictionary<ServerEndpoint, LanRoom>();
        try
        {
            while (true)
            {
                var packet = await client.ReceiveAsync(receive.Token);
                if (packet.Buffer.Length > 2048) continue;
                if (TryReadAdvertisement(Encoding.UTF8.GetString(packet.Buffer), packet.RemoteEndPoint.Address, out var room))
                    rooms[room.Endpoint] = room;
            }
        }
        catch (OperationCanceledException) when (timeLimit.IsCancellationRequested && !token.IsCancellationRequested)
        {
            return rooms.Values.OrderBy(room => room.Display, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
    }

    internal static bool TryReadAdvertisement(string message, IPAddress source, out LanRoom room)
    {
        const string nameStart = "[MOTD]";
        const string portStart = "[/MOTD][AD]";
        const string portEnd = "[/AD]";
        room = null!;
        if (!message.StartsWith(nameStart, StringComparison.Ordinal) ||
            !message.EndsWith(portEnd, StringComparison.Ordinal)) return false;
        int separator = message.LastIndexOf(portStart, StringComparison.Ordinal);
        int start = separator + portStart.Length;
        int end = message.Length - portEnd.Length;
        if (separator < nameStart.Length || end <= start ||
            !int.TryParse(message.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ||
            port is < 1 or > 65535) return false;

        var name = string.Concat(message[nameStart.Length..separator].Where(c => !char.IsControl(c))).Trim();
        room = new LanRoom(name.Length == 0 ? "局域网世界" : name, new ServerEndpoint(source.ToString(), port));
        return true;
    }
}