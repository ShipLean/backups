using Amazon;
using Amazon.Runtime;
using Amazon.S3;

namespace ShipLean.Backups.Destinations.S3;

// How the SDK client for an S3 backup destination is set up: its config, and the keys it signs with. Credentials is null
// when the destination names no keys, which leaves the AWS default credential chain (IAM role, environment, profile) to
// the client. Checksums are calculated and validated only when S3 requires it, because the SDK's default checksums are
// rejected by some S3-compatible services.
public sealed record S3ClientSettings(AmazonS3Config Config, AWSCredentials? Credentials)
{
    public static S3ClientSettings From(S3DestinationConfig destination)
    {
        var config = Checked(() => ConfigFor(destination));

        var hasKeyId = !string.IsNullOrEmpty(destination.AccessKeyId);
        var hasSecret = !string.IsNullOrEmpty(destination.SecretKey);
        if (hasKeyId != hasSecret)
        {
            throw new BackupDestinationException("The s3 backup destination needs both an access key id and a secret key, or neither.");
        }

        AWSCredentials? credentials = hasKeyId ? new BasicAWSCredentials(destination.AccessKeyId, destination.SecretKey) : null;
        return new S3ClientSettings(config, credentials);
    }

    // Leaves out the credentials and whatever of the URL can hold one, so the settings are safe to log.
    public override string ToString()
        => $"S3ClientSettings {{ ServiceURL = {EndpointUrlText.Printable(Config.ServiceURL)}, Region = {Config.RegionEndpoint?.SystemName ?? Config.AuthenticationRegion}, ForcePathStyle = {Config.ForcePathStyle}, Credentials = {(Credentials is null ? "default chain" : "***")} }}";

    public AmazonS3Client CreateClient() => Checked(() => Credentials is null ? new AmazonS3Client(Config) : new AmazonS3Client(Credentials, Config));

    private static AmazonS3Config ConfigFor(S3DestinationConfig destination)
    {
        var config = new AmazonS3Config
        {
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            ForcePathStyle = destination.ForcePathStyle,
        };
        if (!string.IsNullOrWhiteSpace(destination.EndpointUrl))
        {
            config.ServiceURL = destination.EndpointUrl;
            // The SDK takes "host:9000" or an ftp URL here and only fails at the first call, with no word of the endpoint.
            if (!Uri.TryCreate(config.ServiceURL, UriKind.Absolute, out var endpoint) || !EndpointUrlText.IsHttp(endpoint))
            {
                throw Invalid();
            }

            config.AuthenticationRegion = destination.Region;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(destination.Region);
        }

        return config;
    }

    // The SDK refuses a bad endpoint URL or region by repeating it, and a URL can hold a password.
    private static T Checked<T>(Func<T> make)
    {
        try
        {
            return make();
        }
        catch (AmazonClientException)
        {
            throw Invalid();
        }
    }

    private static BackupDestinationException Invalid() => new("The s3 backup destination's endpoint URL or region is not valid.");
}
