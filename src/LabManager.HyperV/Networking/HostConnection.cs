using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using LabManager.Core.Networking;

namespace LabManager.HyperV.Networking;

/// <summary>Tests the connection of this host around a change that can interrupt it.</summary>
public interface IHostConnection
{
    /// <param name="now">Tells the router and the DNS servers, which the change can have replaced.</param>
    Task<ConnectionTest> TestAsync(HostNetwork now, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when a computer answers a ping or accepts a connection to the service this host uses there. Many never
    /// do, for example a PC that someone uses this host from.
    /// </summary>
    Task<bool> AnswersAsync(HostPeer peer, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>
    /// True when a computer on the network of this adapter says that it has the address (ARP). Every computer does,
    /// also one that answers no ping. As long as nobody does, Windows does not use the address as a router.
    /// </summary>
    Task<bool> IsThereAsync(Ipv4Address address, int interfaceIndex, CancellationToken cancellationToken = default) => Task.FromResult(true);

    /// <summary>
    /// True while someone is connected to the remote session that this process runs in, and false when that
    /// connection has ended. Null when the process does not run in a remote session.
    /// </summary>
    bool? HasRemoteUser() => null;
}

public sealed class HostConnection : IHostConnection
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    public async Task<ConnectionTest> TestAsync(HostNetwork now, CancellationToken cancellationToken = default)
    {
        var gateway = PingAsync(now.FindDefaultRoute()?.NextHop);
        var dns = Task.WhenAll((now.FindConnection()?.DnsServers ?? []).Select(s => AnswersDnsAsync(new IPEndPoint(ToAddress(s), 53), cancellationToken)));

        return new ConnectionTest(await gateway, (await dns).Any(answers => answers));
    }

    public bool? HasRemoteUser() => RemoteSession.HasUser();

    public async Task<bool> AnswersAsync(HostPeer peer, CancellationToken cancellationToken = default)
    {
        if (await PingAsync(peer.Address)) return true;
        if (peer.ServicePort is not { } port) return false;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);

        try
        {
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(ToAddress(peer.Address), port, limit.Token);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public Task<bool> IsThereAsync(Ipv4Address address, int interfaceIndex, CancellationToken cancellationToken = default) =>
        Task.Run(() => AddressResolution.Answers(ToAddress(address), interfaceIndex), cancellationToken);

    private static async Task<bool> PingAsync(Ipv4Address? address)
    {
        if (address is not { } target) return false;

        try
        {
            using var ping = new Ping();
            return (await ping.SendPingAsync(ToAddress(target), (int)Timeout.TotalMilliseconds)).Status == IPStatus.Success;
        }
        catch (PingException)
        {
            return false;
        }
    }

    /// <summary>
    /// Asks for the root name servers. Any answer counts, also a refusal: it shows that packets go both ways.
    /// </summary>
    internal static async Task<bool> AnswersDnsAsync(IPEndPoint server, CancellationToken cancellationToken)
    {
        var id = (ushort)Random.Shared.Next(1, ushort.MaxValue);
        byte[] query =
        [
            (byte)(id >> 8), (byte)id,
            0x01, 0x00, // a standard query, recursion wanted
            0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // one question
            0x00, 0x00, 0x02, 0x00, 0x01, // the root, NS, IN
        ];

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);

        try
        {
            using var client = new UdpClient(AddressFamily.InterNetwork);
            client.Connect(server);
            await client.SendAsync(query, limit.Token);
            var answer = (await client.ReceiveAsync(limit.Token)).Buffer;

            // The same id, and marked as a response.
            return answer.Length >= 12 && answer[0] == query[0] && answer[1] == query[1] && (answer[2] & 0x80) != 0;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static IPAddress ToAddress(Ipv4Address address) => IPAddress.Parse(address.ToString());
}
