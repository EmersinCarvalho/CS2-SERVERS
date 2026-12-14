using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace CS2Servers.Core.Operations;

public interface IRconClient
{
    Task<IReadOnlyList<string>> ExecuteAsync(
        string host,
        int port,
        string password,
        string command,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ExecuteAsync(
        string host,
        int port,
        string password,
        string command,
        TimeSpan? timeout,
        int? expectedProcessId,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(host, port, password, command, timeout, cancellationToken);
}

public sealed class SystemRconClient : IRconClient
{
    public Task<IReadOnlyList<string>> ExecuteAsync(
        string host,
        int port,
        string password,
        string command,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        RconClient.ExecuteAsync(host, port, password, command, timeout, expectedProcessId: null, cancellationToken);

    public Task<IReadOnlyList<string>> ExecuteAsync(
        string host,
        int port,
        string password,
        string command,
        TimeSpan? timeout,
        int? expectedProcessId,
        CancellationToken cancellationToken = default) =>
        RconClient.ExecuteAsync(host, port, password, command, timeout, expectedProcessId, cancellationToken);
}

public static class RconClient
{
    private const int AuthRequest = 3;
    private const int CommandRequest = 2;
    private const int AuthResponse = 2;
    private const int ResponseValue = 0;
    private const int MaxPacketBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromMilliseconds(150);

    public static string ResolveLocalEndpointHost(
        string host,
        int port,
        Func<IEnumerable<IPEndPoint>>? activeListenersProvider = null) =>
        ResolveLocalEndpointHost(host, port, expectedProcessId: null, pidListenersProvider: null, activeListenersProvider);

    public static string ResolveLocalEndpointHost(
        string host,
        int port,
        int? expectedProcessId,
        Func<IEnumerable<(IPEndPoint Endpoint, int ProcessId)>>? pidListenersProvider = null,
        Func<IEnumerable<IPEndPoint>>? activeListenersProvider = null,
        Func<IEnumerable<IPAddress>>? localAddressesProvider = null)
    {
        if (!string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return host;
        }

        if (expectedProcessId is int targetPid)
        {
            IReadOnlyList<(IPEndPoint Endpoint, int ProcessId)>? ownedListeners = null;
            try
            {
                ownedListeners = pidListenersProvider is not null
                    ? pidListenersProvider().ToArray()
                    : GetActiveTcpListenersWithPid();
            }
            catch
            {
                ownedListeners = null;
            }

            if (ownedListeners is not null)
            {
                var localSet = GetLocalMachineIPv4Set(localAddressesProvider);
                string? ownedLanMatch = null;
                bool otherPidOnPort = false;

                foreach (var (endpoint, pid) in ownedListeners)
                {
                    if (endpoint.Port != port || endpoint.AddressFamily != AddressFamily.InterNetwork)
                        continue;

                    bool isLocal = IPAddress.IsLoopback(endpoint.Address)
                        || endpoint.Address.Equals(IPAddress.Any)
                        || localSet.Contains(endpoint.Address);
                    if (!isLocal)
                        continue;

                    if (pid == targetPid)
                    {
                        if (IPAddress.IsLoopback(endpoint.Address) || endpoint.Address.Equals(IPAddress.Any))
                            return "127.0.0.1";
                        ownedLanMatch ??= endpoint.Address.ToString();
                    }
                    else if (pid > 0)
                    {
                        otherPidOnPort = true;
                    }
                }

                if (ownedLanMatch is not null)
                    return ownedLanMatch;
                if (otherPidOnPort)
                    throw new IOException($"Porta RCON {port} ocupada por processo externo não confirmado (PID esperado {targetPid}).");
            }
        }

        try
        {
            IEnumerable<IPEndPoint> listeners = activeListenersProvider is not null
                ? activeListenersProvider()
                : IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();

            var localSet = GetLocalMachineIPv4Set(localAddressesProvider);
            string? nonLoopbackMatch = null;
            foreach (var endpoint in listeners)
            {
                if (endpoint.Port != port || endpoint.AddressFamily != AddressFamily.InterNetwork)
                    continue;

                if (IPAddress.IsLoopback(endpoint.Address) || endpoint.Address.Equals(IPAddress.Any))
                    return "127.0.0.1";

                if (localSet.Contains(endpoint.Address))
                    nonLoopbackMatch ??= endpoint.Address.ToString();
            }

            return nonLoopbackMatch ?? "127.0.0.1";
        }
        catch
        {
            return "127.0.0.1";
        }
    }

    public static Task<IReadOnlyList<string>> ExecuteAsync(
        string host,
        int port,
        string password,
        string command,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(host, port, password, command, timeout, expectedProcessId: null, cancellationToken);

    public static async Task<IReadOnlyList<string>> ExecuteAsync(
        string host,
        int port,
        string password,
        string command,
        TimeSpan? timeout,
        int? expectedProcessId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("Host inválido.", nameof(host));
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("Credencial RCON ausente.", nameof(password));
        if (string.IsNullOrWhiteSpace(command)) throw new ArgumentException("Comando vazio.", nameof(command));

        string targetHost = ResolveLocalEndpointHost(host, port, expectedProcessId);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));
        var token = cts.Token;

        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(targetHost, port, token);
        }
        catch (SocketException)
        {
            throw new IOException("Terminal RCON indisponível na porta configurada.");
        }

        await using var stream = client.GetStream();
        const int authId = 1001;
        const int commandId = 1002;
        const int endId = 1003;

        await WritePacketAsync(stream, authId, AuthRequest, password, token);

        var readBuffer = new List<byte>(4096);
        byte[] chunk = new byte[16384];
        bool authenticated = false;
        bool receivedEndPayload = false;
        var output = new List<string>();

        while (true)
        {
            while (TryPopPacket(readBuffer, out int id, out int type, out string body))
            {
                if (!authenticated)
                {
                    if (type == ResponseValue && string.IsNullOrEmpty(body))
                        continue;

                    if (type != AuthResponse || id != authId)
                        throw new UnauthorizedAccessException("Autenticação RCON recusada pelo servidor.");

                    authenticated = true;
                    await WritePacketAsync(stream, commandId, CommandRequest, command, token);
                    await WritePacketAsync(stream, endId, CommandRequest, "", token);
                    continue;
                }

                if (type == ResponseValue && (id == commandId || id == endId))
                {
                    if (string.IsNullOrEmpty(body))
                    {
                        if (id == endId)
                            return output;
                        continue;
                    }

                    foreach (string line in body.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
                        output.Add(line);

                    if (id == endId)
                        receivedEndPayload = true;
                }
            }

            if (receivedEndPayload)
            {
                using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                drainCts.CancelAfter(DrainTimeout);
                int drained;
                try
                {
                    drained = await stream.ReadAsync(chunk, drainCts.Token);
                }
                catch (Exception ex) when ((ex is OperationCanceledException && !token.IsCancellationRequested) || ex is IOException)
                {
                    return output;
                }

                if (drained == 0)
                    return output;

                readBuffer.AddRange(chunk.AsSpan(0, drained));
                continue;
            }

            int bytesRead = await stream.ReadAsync(chunk, token);
            if (bytesRead == 0)
                throw new IOException("Ligação RCON encerrada pelo servidor antes da resposta.");
            readBuffer.AddRange(chunk.AsSpan(0, bytesRead));
        }
    }

    private static async Task WritePacketAsync(NetworkStream stream, int id, int type, string body, CancellationToken token)
    {
        byte[] text = Encoding.UTF8.GetBytes(body);
        int size = 10 + text.Length;
        byte[] buffer = new byte[size + 4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), size);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(4, 4), id);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(8, 4), type);
        text.CopyTo(buffer, 12);
        await stream.WriteAsync(buffer, token);
        await stream.FlushAsync(token);
    }

    private static bool TryPopPacket(List<byte> buffer, out int id, out int type, out string body)
    {
        id = 0;
        type = 0;
        body = "";
        if (buffer.Count < 4) return false;

        byte[] header = [buffer[0], buffer[1], buffer[2], buffer[3]];
        int size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size < 10 || size > MaxPacketBytes)
            throw new IOException("Resposta RCON com tamanho inválido.");

        if (buffer.Count < size + 4) return false;

        byte[] packet = new byte[size + 4];
        buffer.CopyTo(0, packet, 0, size + 4);
        buffer.RemoveRange(0, size + 4);

        id = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(4, 4));
        type = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(8, 4));
        int textLen = Math.Max(0, size - 10);
        body = Encoding.UTF8.GetString(packet, 12, textLen);
        return true;
    }

    private static HashSet<IPAddress> GetLocalMachineIPv4Set(Func<IEnumerable<IPAddress>>? localAddressesProvider)
    {
        var set = new HashSet<IPAddress>();
        try
        {
            if (localAddressesProvider is not null)
            {
                foreach (var addr in localAddressesProvider())
                {
                    if (addr.AddressFamily == AddressFamily.InterNetwork)
                        set.Add(addr);
                }
                return set;
            }

            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var unicast in ni.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                        set.Add(unicast.Address);
                }
            }
        }
        catch { }
        return set;
    }

    private static IReadOnlyList<(IPEndPoint Endpoint, int ProcessId)>? GetActiveTcpListenersWithPid()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        const int AfInet = 2;
        const int TcpTableOwnerPidListener = 3;
        const int ErrorInsufficientBuffer = 122;

        int bufferSize = 0;
        uint status = GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, false, AfInet, TcpTableOwnerPidListener, 0);
        if (status != ErrorInsufficientBuffer && bufferSize <= 0)
            return null;

        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            status = GetExtendedTcpTable(buffer, ref bufferSize, false, AfInet, TcpTableOwnerPidListener, 0);
            if (status != 0)
                return null;

            int rowCount = Marshal.ReadInt32(buffer);
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            var list = new List<(IPEndPoint, int)>(Math.Max(0, rowCount));
            IntPtr rowPtr = buffer + 4;
            for (int i = 0; i < rowCount; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr);
                int port = (int)(((row.LocalPort & 0xFF) << 8) | ((row.LocalPort & 0xFF00) >> 8));
                list.Add((new IPEndPoint(new IPAddress(row.LocalAddr), port), row.OwningPid));
                rowPtr += rowSize;
            }
            return list;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public int OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr tcpTable,
        ref int outBufferSize,
        [MarshalAs(UnmanagedType.Bool)] bool sort,
        int ipVersion,
        int tableClass,
        uint reserved);
}
