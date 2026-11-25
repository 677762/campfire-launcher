
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Campfire;

public static class RemoteLanBridge
{
    public const string RoomName = "篝火营地异地房间";
    private static readonly IPEndPoint LocalDiscovery = new(IPAddress.Loopback, 4445);

    public static bool TryParseAddress(string? value, [NotNullWhen(true)] out IPEndPoint? endpoint)
    {
        endpoint = null;
        if (!ServerEndpoint.TryParse(value, out var server) ||
            !IPAddress.TryParse(server.Host, out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != server.Host)
            return false;

        var bytes = address.GetAddressBytes();
        if (bytes[0] != 100 || bytes[1] is < 64 or > 127) return false;
        endpoint = new IPEndPoint(address, server.Port);
        return true;
    }

    public static async Task CheckReachableAsync(IPEndPoint endpoint, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        try { await client.ConnectAsync(endpoint, timeout.Token).ConfigureAwait(false); }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is OperationCanceledException or SocketException)
        {
            throw new InvalidOperationException("无法连通房间。请确认双方的 Tailscale 已连接，且房主正在共享此地址。", ex);
        }
    }

    public static Task<int> RunAsync(IPEndPoint upstream, Func<Task<int>> runGame, CancellationToken token) =>
        RunAsync(upstream, _ => runGame(), token, LocalDiscovery);

    internal static async Task<int> RunAsync(IPEndPoint upstream, Func<int, Task<int>> runGame,
        CancellationToken token, IPEndPoint advertiseTo)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(8);
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var announce = AnnounceAsync(udp, port, advertiseTo, lifetime.Token);
        var workers = new Task[4];
        for (int i = 0; i < workers.Length; i++)
            workers[i] = ForwardConnectionsAsync(listener, upstream, lifetime.Token);

        try { return await runGame(port); }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(workers.Append(announce)).ConfigureAwait(false);
        }
    }

    private static async Task AnnounceAsync(UdpClient udp, int port, IPEndPoint destination, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.5));
        var packet = Encoding.UTF8.GetBytes(FormattableString.Invariant($"[MOTD]{RoomName}[/MOTD][AD]{port}[/AD]"));
        try
        {
            do { await udp.SendAsync(packet, destination, token).ConfigureAwait(false); }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async Task ForwardConnectionsAsync(TcpListener listener, IPEndPoint upstream, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var visitor = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                try { await ForwardAsync(visitor, upstream, token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async Task ForwardAsync(TcpClient visitor, IPEndPoint upstream, CancellationToken token)
    {
        using var host = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            connect.CancelAfter(TimeSpan.FromSeconds(6));
            await host.ConnectAsync(upstream, connect.Token).ConfigureAwait(false);
        }
        visitor.NoDelay = true;
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
        var visitorStream = visitor.GetStream();
        var hostStream = host.GetStream();
        var towardHost = visitorStream.CopyToAsync(hostStream, 16 * 1024, connection.Token);
        var towardVisitor = hostStream.CopyToAsync(visitorStream, 16 * 1024, connection.Token);
        await Task.WhenAny(towardHost, towardVisitor).ConfigureAwait(false);
        await connection.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(towardHost, towardVisitor).ConfigureAwait(false);
    }
}
