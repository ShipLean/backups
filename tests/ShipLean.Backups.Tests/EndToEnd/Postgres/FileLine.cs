using System.Security.Cryptography;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

public static class FileLine
{
    public static string Of(string key, string contentType, byte[] bytes) =>
        $"{key} | {contentType} | {bytes.Length} | {Convert.ToHexStringLower(SHA256.HashData(bytes))}";
}
