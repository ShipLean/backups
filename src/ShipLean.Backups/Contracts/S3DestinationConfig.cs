using ShipLean.Backups.Destinations.S3;

namespace ShipLean.Backups;

public sealed record S3DestinationConfig(
    string Region, string? EndpointUrl, string Bucket, string Prefix, bool ForcePathStyle, string? AccessKeyId, string? SecretKey)
{
    public override string ToString() =>
        $"S3DestinationConfig {{ Region = {Region}, EndpointUrl = {EndpointUrlText.Printable(EndpointUrl)}, Bucket = {Bucket}, Prefix = {Prefix}, ForcePathStyle = {ForcePathStyle}, AccessKeyId = {AccessKeyId}, SecretKey = {(SecretKey is null ? "" : "***")} }}";
}
