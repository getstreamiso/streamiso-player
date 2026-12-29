using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace StreamIso.Player;

/// <summary>
/// The tokens the catalog gives a viewer to open a session's stream, in the place of the viewer password, which is the
/// same for everyone and for good. A token is of one session and lapses:
///
///   v1.&lt;session&gt;.&lt;when it lapses, Unix seconds&gt;.&lt;HMAC-SHA256 of "viewer.v1.&lt;session&gt;.&lt;lapses&gt;"&gt;
///
/// in base64url, with the admin password as the key: only the catalog and the player know it.
/// Whoever comes with a token sends the remote's keys through the catalog, which knows who may control the session;
/// the ones on the data channel are not taken.
/// </summary>
static class ViewerTokens
{
    public const string Prefix = "v1.";

    public static bool IsToken(string? text) => text is not null && text.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Whether the token opens that session now.</summary>
    public static bool Valid(string? token, string session, string key, DateTimeOffset now)
    {
        if (key == "" || !IsToken(token) || token!.Length > 200 || token.Split('.') is not [_, var of, var until, var signature])
        {
            return false;
        }

        return of == session
            && long.TryParse(until, NumberStyles.None, CultureInfo.InvariantCulture, out var lapses)
            && lapses > now.ToUnixTimeSeconds()
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(signature), Encoding.ASCII.GetBytes(Sign(of, lapses, key)));
    }

    /// <summary>The signature of a token, as the catalog makes it (see StreamToken in its domain package).</summary>
    public static string Sign(string session, long lapses, string key)
    {
        var text = "viewer." + Prefix + session + "." + lapses.ToString(CultureInfo.InvariantCulture);
        return Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(text)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
