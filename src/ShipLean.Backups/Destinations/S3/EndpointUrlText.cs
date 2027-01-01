namespace ShipLean.Backups.Destinations.S3;

// An endpoint URL as it may be printed: scheme, host, port and path. User info and a query string can hold a password, and
// text that can't be read as an http URL can't be taken apart, so none of it is printed. An "@" after the host means a
// password with a "/", "?" or "#" in it was read as something else, so that is not printed either.
internal static class EndpointUrlText
{
    public const string Unreadable = "(not an http URL)";

    public static string Printable(string? url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return "";
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && IsHttp(uri) && !(uri.PathAndQuery + uri.Fragment).Contains('@')
            ? uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
            : Unreadable;
    }

    public static bool IsHttp(Uri uri) => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
}
