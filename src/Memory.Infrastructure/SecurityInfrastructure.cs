using System.Security.Cryptography;
using System.Text;
using Memory.Application;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Memory.Infrastructure;

public sealed class AesSecretProtector(IConfiguration configuration, IHostEnvironment environment) : ISecretProtector
{
    private const string LegacyPrefix = "v1:";
    private const string PurposePrefix = "v2:";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = NonceSize + TagSize;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly byte[] _key = DeriveKey(configuration, environment);

    public string Protect(string plaintext)
    {
        if (string.IsNullOrWhiteSpace(plaintext))
        {
            return string.Empty;
        }

        return Encrypt(plaintext, LegacyPrefix, default);
    }

    public string Unprotect(string protectedText)
    {
        if (string.IsNullOrWhiteSpace(protectedText))
        {
            return string.Empty;
        }

        if (!protectedText.StartsWith(LegacyPrefix, StringComparison.Ordinal))
        {
            return protectedText;
        }

        return Decrypt(Convert.FromBase64String(protectedText[LegacyPrefix.Length..]), default);
    }

    public string ProtectForPurpose(string plaintext, string purpose)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        return Encrypt(plaintext, PurposePrefix, EncodePurpose(purpose));
    }

    public string UnprotectForPurpose(string protectedText, string purpose)
    {
        var associatedData = EncodePurpose(purpose);
        if (protectedText?.StartsWith(PurposePrefix, StringComparison.Ordinal) != true)
        {
            throw new CryptographicException("A purpose-bound envelope is required.");
        }

        var payload = Convert.FromBase64String(protectedText[PurposePrefix.Length..]);
        if (payload.Length < HeaderSize)
        {
            throw new CryptographicException("The purpose-bound envelope is incomplete.");
        }

        return Decrypt(payload, associatedData);
    }

    private string Encrypt(string plaintext, string prefix, ReadOnlySpan<byte> associatedData)
    {
        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        var payload = new byte[HeaderSize + plaintextBytes.Length];
        var nonce = payload.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plaintextBytes, payload.AsSpan(HeaderSize), payload.AsSpan(NonceSize, TagSize), associatedData);
        return prefix + Convert.ToBase64String(payload);
    }

    private string Decrypt(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> associatedData)
    {
        var nonce = payload[..NonceSize];
        var tag = payload[NonceSize..HeaderSize];
        var ciphertext = payload[HeaderSize..];
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
        return Encoding.UTF8.GetString(plaintext);
    }

    private static byte[] EncodePurpose(string purpose)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        if (purpose != purpose.Trim() || purpose.Any(char.IsControl))
        {
            throw new ArgumentException("The purpose must be a valid identifier.", nameof(purpose));
        }

        return StrictUtf8.GetBytes(purpose);
    }

    private static byte[] DeriveKey(IConfiguration configuration, IHostEnvironment environment)
    {
        var configuredSecret =
            configuration["ContextHub:SecretKey"]
            ?? configuration["Dashboard:SecretKey"];
        if (!string.IsNullOrWhiteSpace(configuredSecret))
        {
            return SHA256.HashData(Encoding.UTF8.GetBytes(configuredSecret));
        }

        if (environment.IsProduction())
        {
            throw new InvalidOperationException("ContextHub:SecretKey or Dashboard:SecretKey is required in Production.");
        }

        var fallbackSecret = string.Join(
                "|",
                configuration.GetConnectionString("Postgres") ?? string.Empty,
                configuration.GetConnectionString("Redis") ?? string.Empty,
                configuration["ContextHub:InstanceId"] ?? string.Empty,
                configuration["Dashboard:InstanceId"] ?? string.Empty,
                Environment.MachineName);
        return SHA256.HashData(Encoding.UTF8.GetBytes(fallbackSecret));
    }
}
