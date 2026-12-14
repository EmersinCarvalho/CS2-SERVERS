using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CS2Servers.Core.Backups;

public sealed record PortableCredentialEntry(
    string InstanceId,
    string? ServerPassword,
    string? RconPassword);

public static partial class BackupCrypto
{
    private static readonly byte[] Magic = "CS2V2-ENC-1"u8.ToArray(); // 11 bytes
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 600_000;
    public const int MinPassphraseLength = 8;

    [GeneratedRegex(@"^\s*(?:rcon_password|sv_password)\b.*$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex SensitiveCfgLineRegex();

    public static byte[] EncryptWithPassphrase(byte[] plaintext, string? passphrase)
    {
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length < MinPassphraseLength)
            throw new ArgumentException($"A palavra-passe portátil deve ter pelo menos {MinPassphraseLength} caracteres.");

        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase), salt, Iterations, HashAlgorithmName.SHA256, KeySize);

        try
        {
            byte[] cipher = new byte[plaintext.Length];
            byte[] tag = new byte[TagSize];
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintext, cipher, tag);

            byte[] result = new byte[Magic.Length + SaltSize + NonceSize + TagSize + cipher.Length];
            int pos = 0;
            Magic.CopyTo(result, pos); pos += Magic.Length;
            salt.CopyTo(result, pos); pos += SaltSize;
            nonce.CopyTo(result, pos); pos += NonceSize;
            tag.CopyTo(result, pos); pos += TagSize;
            cipher.CopyTo(result, pos);
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static byte[] DecryptWithPassphrase(byte[] envelope, string? passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
            throw new UnauthorizedAccessException("Indique a palavra-passe para desencriptar as credenciais portáteis.");

        int headerSize = Magic.Length + SaltSize + NonceSize + TagSize;
        if (envelope.Length < headerSize || !envelope.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new InvalidDataException("Formato do cofre de credenciais portátil inválido.");

        int pos = Magic.Length;
        ReadOnlySpan<byte> salt = envelope.AsSpan(pos, SaltSize); pos += SaltSize;
        ReadOnlySpan<byte> nonce = envelope.AsSpan(pos, NonceSize); pos += NonceSize;
        ReadOnlySpan<byte> tag = envelope.AsSpan(pos, TagSize); pos += TagSize;
        ReadOnlySpan<byte> cipher = envelope.AsSpan(pos);

        byte[] key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase), salt, Iterations, HashAlgorithmName.SHA256, KeySize);

        try
        {
            byte[] plaintext = new byte[cipher.Length];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plaintext);
            return plaintext;
        }
        catch (CryptographicException)
        {
            throw new UnauthorizedAccessException("Palavra-passe incorreta ou dados adulterados.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static string SanitizeCfgForPortableExport(string cfgContent) =>
        SensitiveCfgLineRegex().Replace(
            cfgContent,
            m =>
            {
                string trimmed = m.Value.TrimStart();
                string key = trimmed.StartsWith("rcon_password", StringComparison.OrdinalIgnoreCase)
                    ? "rcon_password"
                    : "sv_password";
                return $"// {key} removido na exportação portátil";
            });

    public static JsonObject StripPasswordsFromInstancesDocument(
        JsonObject sourceDoc,
        out List<string> strippedCredentials)
    {
        strippedCredentials = [];
        var doc = (JsonObject)sourceDoc.DeepClone();
        if (doc["instances"] is not JsonArray arr)
            return doc;

        foreach (var node in arr.OfType<JsonObject>())
        {
            string id = node["id"]?.GetValue<string>() ?? "desconhecida";
            if (node["config"] is not JsonObject cfg) continue;

            if (cfg["password"]?.GetValue<string>() is string pw && !string.IsNullOrEmpty(pw))
            {
                cfg["password"] = "";
                strippedCredentials.Add($"{id}: password do servidor (sv_password)");
            }

            if (cfg["customOptions"]?.GetValue<string>() is string opts && !string.IsNullOrEmpty(opts))
            {
                string cleaned = SensitiveCfgLineRegex().Replace(opts, "").Trim();
                if (!string.Equals(cleaned, opts.Trim(), StringComparison.Ordinal))
                {
                    cfg["customOptions"] = cleaned;
                    strippedCredentials.Add($"{id}: diretivas sensíveis em customOptions");
                }
            }
        }

        return doc;
    }
}
