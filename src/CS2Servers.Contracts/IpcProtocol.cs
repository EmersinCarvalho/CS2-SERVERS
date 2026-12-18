using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CS2Servers.Contracts;

public static class IpcProtocol
{
    public const int CurrentVersion = 1;
    public const int MaxMessageBytes = 4 * 1024 * 1024; // 4 MiB hard ceiling
    public const int DefaultRequestTimeoutMs = 15_000;
    public const int LongOperationTimeoutMs = 300_000;

    public static string ComputeScopeHash(string profileDirectory, string userSid)
    {
        string normalizedDir = Path.GetFullPath(profileDirectory).TrimEnd(Path.DirectorySeparatorChar).ToLowerInvariant();
        string input = $"{normalizedDir}|{userSid.Trim().ToUpperInvariant()}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    public static string BuildCommandPipeName(string profileDirectory, string userSid) =>
        $"CS2ServersV2_CMD_{ComputeScopeHash(profileDirectory, userSid)}";

    public static string BuildEventPipeName(string profileDirectory, string userSid) =>
        $"CS2ServersV2_EVT_{ComputeScopeHash(profileDirectory, userSid)}";

    public static string BuildProfileMutexName(string profileDirectory, string userSid) =>
        $@"Local\CS2ServersV2_Worker_{ComputeScopeHash(profileDirectory, userSid)}";

    public static string BuildBaseMutexName(string canonicalBasePath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalBasePath.Trim().ToLowerInvariant()));
        return $@"Local\CS2ServersV2_Base_{Convert.ToHexString(hash)[..16].ToLowerInvariant()}";
    }

    public static async Task WriteFrameAsync(Stream stream, string jsonPayload, CancellationToken token)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(jsonPayload);
        if (bytes.Length == 0 || bytes.Length > MaxMessageBytes)
            throw new InvalidDataException($"Tamanho de mensagem IPC fora dos limites ({bytes.Length} bytes; máximo {MaxMessageBytes}).");

        byte[] lenPrefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenPrefix, bytes.Length);
        await stream.WriteAsync(lenPrefix, token).ConfigureAwait(false);
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    public static async Task<string?> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        byte[] lenBuf = new byte[4];
        int headerRead = await ReadExactOrZeroAsync(stream, lenBuf, token).ConfigureAwait(false);
        if (headerRead == 0)
            return null;
        if (headerRead < 4)
            throw new EndOfStreamException("Cabeçalho de mensagem IPC truncado.");

        int length = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
        if (length <= 0 || length > MaxMessageBytes)
            throw new InvalidDataException($"Comprimento de frame IPC inválido ou excessivo ({length} bytes).");

        byte[] payload = new byte[length];
        int bodyRead = await ReadExactOrZeroAsync(stream, payload, token).ConfigureAwait(false);
        if (bodyRead < length)
            throw new EndOfStreamException("Corpo de mensagem IPC truncado.");

        return Encoding.UTF8.GetString(payload);
    }

    private static async Task<int> ReadExactOrZeroAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token).ConfigureAwait(false);
            if (n == 0)
                return total;
            total += n;
        }
        return total;
    }
}

public enum IpcErrorCode
{
    None,
    Unauthorized,
    ProtocolMismatch,
    PayloadTooLarge,
    InvalidRequest,
    NotFound,
    MaintenanceBlocked,
    Timeout,
    InternalError
}
