using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TheLibrary.Server.Services;

// Passphrase encryption for the credentials in a backup: PBKDF2-SHA256 derives an
// AES-256-GCM key from a fresh salt per backup. The passphrase comes from server
// configuration (Backup:Passphrase), never from the API or the database: a caller who
// could choose it could simply export with their own and read the keys back, and one
// kept in the database would be lost with it.
public static class BackupSecrets
{
    public const string ConfigKey = "Backup:Passphrase";

    private const int Iterations = 600_000, SaltSize = 16, NonceSize = 12, TagSize = 16;

    // Version 1 fixes the algorithm and sizes above. Data = salt | nonce | tag | ciphertext.
    public sealed record Sealed(int Version, byte[] Data);

    public static Sealed Encrypt(IReadOnlyDictionary<string, string> secrets, string passphrase)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(secrets);
        var data = new byte[SaltSize + NonceSize + TagSize + plain.Length];
        var span = data.AsSpan();
        RandomNumberGenerator.Fill(span[..(SaltSize + NonceSize)]);
        using var aes = new AesGcm(DeriveKey(passphrase, span[..SaltSize]), TagSize);
        aes.Encrypt(span.Slice(SaltSize, NonceSize), plain,
            span[(SaltSize + NonceSize + TagSize)..], span.Slice(SaltSize + NonceSize, TagSize));
        return new Sealed(1, data);
    }

    // Null when the passphrase is wrong or the data is damaged or unrecognised.
    public static Dictionary<string, string>? TryDecrypt(Sealed box, string passphrase)
    {
        const int header = SaltSize + NonceSize + TagSize;
        if (box.Version != 1 || box.Data is null || box.Data.Length < header) return null;
        var span = box.Data.AsSpan();
        var plain = new byte[span.Length - header];
        using var aes = new AesGcm(DeriveKey(passphrase, span[..SaltSize]), TagSize);
        try
        {
            aes.Decrypt(span.Slice(SaltSize, NonceSize), span[header..],
                span.Slice(SaltSize + NonceSize, TagSize), plain);
        }
        catch (AuthenticationTagMismatchException) { return null; }
        return JsonSerializer.Deserialize<Dictionary<string, string>>(plain);
    }

    private static byte[] DeriveKey(string passphrase, ReadOnlySpan<byte> salt)
        => Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, Iterations, HashAlgorithmName.SHA256, 32);
}
