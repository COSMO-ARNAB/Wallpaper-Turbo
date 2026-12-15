using System.Security.Cryptography;
using System.Text;
using WallpaperTurbo.Core.Updates.Models;

namespace WallpaperTurbo.Updater.Services;

public static class PublisherSignature
{
    // Public key from the publisher's existing release certificate. Rotate via a signed bridge release.
    private const string PublicKey = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA5KvgbO6RCCJbJ/KteK0D2qnE0TspZKucMKDKp5laTOYAASLzGlUoXvXeWghkzBdMCm7/F0FB10uNcBD5lUcs9CgHKftbfus51Qr/d060U8WR/hxTA15Tht/V/yL75N01A+vGodnxkfZDSxwEBIYUbO4HTEQcjxtJONCHwHHNM0CYcEDLk4FZ6/HsyDL1wHWunQvJ01FzDrXJZE5ilYjv6YMtaRilrwNlF1wRsyFTZWqPzEDYgUxIPgJ+KwzUWmj352hJmKbUkM/0Red4ykIB8TYIbw2PGch1YiHaSXRtddXon+ZPfR0xT9C5a6w+8/JWUu8e85sfZfCpXFuISnfuTQIDAQAB";

    public static bool IsValid(UpdateManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.PublisherSignature)) return false;
        var payload = FormattableString.Invariant(
            $"WallpaperTurbo/v1|{manifest.Version}|{manifest.Channel.ToString().ToLowerInvariant()}|{manifest.FileSizeBytes}|{manifest.Sha256Hash.ToLowerInvariant()}");
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
            return rsa.VerifyData(Encoding.UTF8.GetBytes(payload), Convert.FromBase64String(manifest.PublisherSignature),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }
}
