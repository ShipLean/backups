using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Text;

namespace ShipLean.Backups.Tests.Destinations.S3;

// An S3 endpoint that answers each request as the test says, for what a real server won't do on demand.
internal sealed class ScriptedS3Server : IDisposable
{
    public const string AccessKeyId = "AKIAREFUSEDKEYID";
    public const string SecretKey = "refusedSecretKeyValue";
    public const string Bucket = "scripted";

    private readonly HttpListener _listener = new();
    private readonly ConcurrentQueue<Request> _requests = new();
    private readonly TaskCompletionSource _closed = new();
    private readonly Func<Request, Reply> _answer;

    public ScriptedS3Server(Func<Request, Reply> answer)
    {
        _answer = answer;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            var url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
            Config = new S3DestinationConfig("us-east-1", url, Bucket, "", true, AccessKeyId, SecretKey);
        }

        _listener.Prefixes.Add(Config.EndpointUrl + "/");
        _listener.Start();
        _ = ServeAsync();
    }

    public S3DestinationConfig Config { get; }

    // In the order they arrived.
    public IReadOnlyCollection<Request> Requests => _requests;

    // Refuses every request and repeats the keys and a signed URL in its error text, as a badly behaved server might.
    public static ScriptedS3Server Refusing(string errorCode)
    {
        var message = $"Refused {AccessKeyId} {SecretKey} at https://s3.example.test/b/a?X-Amz-Credential={AccessKeyId}&X-Amz-Signature=abc123";
        return new ScriptedS3Server(_ => Error(HttpStatusCode.Forbidden, errorCode, message));
    }

    public static Reply Ok(string body = "") => new(HttpStatusCode.OK, Encoding.UTF8.GetBytes(body));

    public static Reply Error(HttpStatusCode status, string code, string message = "Scripted.") => new(status, Encoding.UTF8.GetBytes(
        $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>{SecurityElement.Escape(code)}</Code><Message>{SecurityElement.Escape(message)}</Message></Error>"));

    // Never answers.
    public static Reply Stall() => new(HttpStatusCode.OK, [], Stalls: true);

    public void Dispose()
    {
        _closed.TrySetResult();
        _listener.Close();
    }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                _ = AnswerAsync(await _listener.GetContextAsync());
            }
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
            // The test closed the server.
        }
    }

    private async Task AnswerAsync(HttpListenerContext context)
    {
        try
        {
            using var body = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(body);
            var request = new Request(context.Request.HttpMethod, context.Request.RawUrl!, body.ToArray());
            var reply = _answer(request);
            _requests.Enqueue(request);
            if (reply.Stalls)
            {
                await _closed.Task;
                return;
            }

            context.Response.StatusCode = (int)reply.Status;
            context.Response.ContentType = "application/xml";
            if (request.Url.Contains("partNumber="))
            {
                context.Response.AddHeader("ETag", "\"scripted\"");
            }

            if (request.Method != "HEAD")
            {
                context.Response.ContentLength64 = reply.Body.Length;
                await context.Response.OutputStream.WriteAsync(reply.Body);
            }

            context.Response.Close();
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException)
        {
            // The client gave up, or the test closed the server.
        }
    }

    public sealed record Request(string Method, string Url, byte[] Body);

    public sealed record Reply(HttpStatusCode Status, byte[] Body, bool Stalls = false);
}
