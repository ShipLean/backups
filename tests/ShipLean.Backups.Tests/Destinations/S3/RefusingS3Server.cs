using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Text;

namespace ShipLean.Backups.Tests.Destinations.S3;

// An S3 endpoint that refuses every request and repeats the keys and a signed URL in its error text, as a badly behaved
// server or proxy might.
internal sealed class RefusingS3Server : IDisposable
{
    public const string AccessKeyId = "AKIAREFUSEDKEYID";
    public const string SecretKey = "refusedSecretKeyValue";

    private readonly HttpListener _listener = new();
    private readonly string _body;

    public RefusingS3Server(string errorCode)
    {
        var message = $"Refused {AccessKeyId} {SecretKey} at https://s3.example.test/refused/a?X-Amz-Credential={AccessKeyId}&X-Amz-Signature=abc123";
        _body = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>{SecurityElement.Escape(errorCode)}</Code><Message>{SecurityElement.Escape(message)}</Message></Error>";

        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            var url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
            Config = new S3DestinationConfig("us-east-1", url, "refused", "", true, AccessKeyId, SecretKey);
        }

        _listener.Prefixes.Add(Config.EndpointUrl + "/");
        _listener.Start();
        _ = ServeAsync();
    }

    public S3DestinationConfig Config { get; }

    public void Dispose() => _listener.Close();

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                var context = await _listener.GetContextAsync();
                await context.Request.InputStream.CopyToAsync(Stream.Null);
                var bytes = Encoding.UTF8.GetBytes(_body);
                context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                context.Response.ContentType = "application/xml";
                if (context.Request.HttpMethod != "HEAD")
                {
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                }

                context.Response.Close();
            }
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
            // The test closed the server.
        }
    }
}
