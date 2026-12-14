using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class RconClientTests
{
    [Fact]
    public async Task AuthenticatesExecutesCommandAndRejectsInvalidPasswordWithoutExposingSecret()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            for (int conn = 0; conn < 2; conn++)
            {
                using var client = await listener.AcceptTcpClientAsync();
                await using var stream = client.GetStream();
                while (true)
                {
                    byte[] lenBuf = new byte[4];
                    int read = await stream.ReadAsync(lenBuf);
                    if (read == 0) break;
                    int size = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                    byte[] bodyBuf = new byte[size];
                    await stream.ReadExactlyAsync(bodyBuf);
                    int id = BinaryPrimitives.ReadInt32LittleEndian(bodyBuf.AsSpan(0, 4));
                    int type = BinaryPrimitives.ReadInt32LittleEndian(bodyBuf.AsSpan(4, 4));
                    string text = Encoding.UTF8.GetString(bodyBuf, 8, size - 10);

                    if (type == 3)
                    {
                        await SendAsync(stream, id, 0, "");
                        bool ok = text == "good-secret";
                        await SendAsync(stream, ok ? id : -1, 2, "");
                    }
                    else if (type == 2)
                    {
                        if (text == "status")
                            await SendAsync(stream, id, 0, "hostname: Lab\nplayers : 0 humans, 0 bots (12 max)");
                        else
                            await SendAsync(stream, id, 0, "");
                    }
                }
            }
        });

        var lines = await RconClient.ExecuteAsync("127.0.0.1", port, "good-secret", "status");
        Assert.Contains(lines, l => l.Contains("players : 0 humans"));

        var authEx = await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            RconClient.ExecuteAsync("127.0.0.1", port, "wrong-secret", "status"));
        Assert.DoesNotContain("wrong-secret", authEx.Message);
        Assert.DoesNotContain("good-secret", authEx.Message);

        await serverTask;
    }

    [Fact]
    public async Task ReadsCs2EndSentinelPayloadAndLargeFragmentedResponses()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        string bigPayload = string.Join('\n', Enumerable.Range(0, 4000).Select(i => $"cvar_{i:0000} : 0 : release : Entry {i}"));
        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            while (true)
            {
                byte[] lenBuf = new byte[4];
                int read = await stream.ReadAsync(lenBuf);
                if (read == 0) break;
                int size = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                byte[] bodyBuf = new byte[size];
                await stream.ReadExactlyAsync(bodyBuf);
                int id = BinaryPrimitives.ReadInt32LittleEndian(bodyBuf.AsSpan(0, 4));
                int type = BinaryPrimitives.ReadInt32LittleEndian(bodyBuf.AsSpan(4, 4));
                string text = Encoding.UTF8.GetString(bodyBuf, 8, size - 10);

                if (type == 3)
                {
                    await SendAsync(stream, id, 0, "");
                    await SendAsync(stream, id, 2, "");
                }
                else if (type == 2 && !string.IsNullOrEmpty(text))
                {
                    // Simulate CS2 coalescing payload onto the pipelined end sentinel ID (1003) followed by empty 1003.
                    await SendAsync(stream, id + 1, 0, bigPayload);
                    await SendAsync(stream, id + 1, 0, "");
                }
            }
        });

        var lines = await RconClient.ExecuteAsync("127.0.0.1", port, "secret", "cvarlist", TimeSpan.FromSeconds(5));
        Assert.Equal(4000, lines.Count);
        Assert.Contains("cvar_3999 : 0 : release : Entry 3999", lines);
        await serverTask;
    }

    [Fact]
    public void ResolveLocalEndpointHostRestrictsToConfirmedPidLocalAddresses()
    {
        var lanIp = IPAddress.Parse("192.168.1.214");
        var externalIp = IPAddress.Parse("198.51.100.10");

        string matched = RconClient.ResolveLocalEndpointHost(
            "127.0.0.1",
            27115,
            expectedProcessId: 4242,
            pidListenersProvider: () =>
            [
                (new IPEndPoint(externalIp, 27115), 4242),
                (new IPEndPoint(lanIp, 27115), 4242)
            ],
            localAddressesProvider: () => [IPAddress.Loopback, lanIp]);
        Assert.Equal("192.168.1.214", matched);

        var ex = Assert.Throws<IOException>(() => RconClient.ResolveLocalEndpointHost(
            "127.0.0.1",
            27115,
            expectedProcessId: 4242,
            pidListenersProvider: () => [(new IPEndPoint(lanIp, 27115), 9999)],
            localAddressesProvider: () => [IPAddress.Loopback, lanIp]));
        Assert.Contains("processo externo", ex.Message);
    }

    private static async Task SendAsync(NetworkStream stream, int id, int type, string body)
    {
        byte[] text = Encoding.UTF8.GetBytes(body);
        int size = 10 + text.Length;
        byte[] buf = new byte[size + 4];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), size);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), id);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), type);
        text.CopyTo(buf, 12);
        await stream.WriteAsync(buf);
    }
}
