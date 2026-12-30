using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StreamIso.Player;

/// <summary>
/// The player's web port (PLAYER_PORT outside the container). Each session's calls are under its number
/// (/1/..., /2/...):
///   GET  /&lt;n&gt;/                  the stream page (www/index.html), opened in the catalog's iframe as
///                               /&lt;n&gt;/?usr=...&amp;pwd=...&amp;cast=1; it speaks the postMessage bridge
///                               the player page expects (docs/API.md, "The video stream")
///   POST /&lt;n&gt;/api/webrtc/offer  {sdp, password, host} -> {sdp}: one WebRTC viewer, with the catalog's token
///                               (see <see cref="ViewerTokens"/>) as the password. Open to any origin (CORS),
///                               for the TV apps' own client
/// and the admin calls the catalog uses (catalog/internal/adapters/playerapi), as Neko's API had them:
///   POST /api/login             {username, password} -> {token}, with the admin password (see Secrets); also
///                               under a session's number, for every session
///   GET  /&lt;n&gt;/api/room/broadcast  {is_active, url}; POST .../start, .../stop: HLS in HLS_DIR/&lt;n&gt;
///   GET  /&lt;n&gt;/api/room/viewers    {count}: the WebRTC viewers connected (a page in the background too)
///   GET  /&lt;n&gt;/api/room/screen     {width, height, rate}; POST: the largest picture sent
/// </summary>
sealed class Web
{
    readonly Settings settings;
    readonly Func<int, Broadcaster?> session;
    readonly ConcurrentDictionary<string, DateTime> tokens = new(); // the admin's, with when each was last used
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>session: the stream of session n, or null if there is none.</summary>
    public Web(Settings settings, Func<int, Broadcaster?> session)
    {
        this.settings = settings;
        this.session = session;
    }

    // "/2/api/room/screen" -> (session 2's stream, "/api/room/screen"); a path with no session's number keeps
    // its stream null.
    (Broadcaster? Stream, string Path) Route(string path)
    {
        var slash = path.IndexOf('/', 1);
        var head = slash < 0 ? path[1..] : path[1..slash];
        if (int.TryParse(head, out var n) && head == n.ToString() && session(n) is { } stream)
        {
            return (stream, slash < 0 ? "/" : path[slash..]);
        }

        return (null, path);
    }

    public void Start(CancellationToken stop)
    {
        var http = new HttpListener();
        http.Prefixes.Add($"http://*:{settings.HttpPort}/");
        http.Start();
        stop.Register(http.Stop);
        Log.Write($"web on port {settings.HttpPort}");
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await http.GetContextAsync();
                }
                catch (Exception) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    Log.Write("web: " + e.Message); // one request that failed to arrive: the next ones still come
                    await Task.Delay(200);
                    continue;
                }

                _ = Task.Run(() => Handle(ctx));
            }
        });
    }

    async Task Handle(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        try
        {
            var (stream, path) = Route(req.Url!.AbsolutePath);
            if (stream is null && path is not ("/api/login" or "/api/log" or "/api/bluray" or "/api/bluray/still" or "/api/bluray/sound"))
            {
                await Reply(ctx, 404, new { message = "not found" });
                return;
            }

            if (path == "/api/webrtc/offer")
            {
                // The TV apps run from a packaged page (origin "null") and post the offer themselves. The
                // viewer password guards it, as it guards the stream page anyone on the network can open.
                ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
            }

            if (stream is not null && path == "/" && !req.Url.AbsolutePath.EndsWith('/'))
            {
                // "/2": the page's relative calls need "/2/"
                ctx.Response.Redirect(req.Url.AbsolutePath + "/" + req.Url.Query);
                ctx.Response.Close();
                return;
            }

            switch (req.HttpMethod, path)
            {
                case ("GET", "/") or ("GET", "/index.html"):
                    await File(ctx, "index.html", "text/html; charset=utf-8");
                    break;
                case ("OPTIONS", "/api/webrtc/offer"):
                    ctx.Response.Headers["Access-Control-Allow-Methods"] = "POST";
                    ctx.Response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
                    await Reply(ctx, 204, null);
                    break;
                case ("POST", "/api/webrtc/offer"):
                    await Offer(ctx, stream!);
                    break;
                case ("POST", "/api/login"):
                    var login = await Body<Login>(ctx);
                    if (settings.AdminPassword != "" && Same(login?.Password, settings.AdminPassword))
                    {
                        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
                        foreach (var (old, used) in tokens)
                        {
                            if (DateTime.UtcNow - used > TokenLife)
                            {
                                tokens.TryRemove(old, out _);
                            }
                        }

                        tokens[token] = DateTime.UtcNow;
                        await Reply(ctx, 200, new { id = "streamiso", token, profile = new { name = login!.Username, is_admin = true } });
                    }
                    else
                    {
                        await Reply(ctx, 401, new { message = "invalid username or password" });
                    }

                    break;
                case ("GET", "/api/bluray") or ("GET", "/api/bluray/still") or ("GET", "/api/bluray/sound"):
                    if (!Admin(req))
                    {
                        await Reply(ctx, 401, new { message = "no session" });
                        break;
                    }

                    await BlurayCall(ctx, path);
                    break;
                case ("GET", "/api/log"):
                    // the last lines of the player's log, newest first (the admin's token, as the room's calls)
                    if (!Admin(req))
                    {
                        await Reply(ctx, 401, new { message = "no session" });
                        break;
                    }

                    await Reply(ctx, 200, new { lines = LogBook.Lines() });
                    break;
                case (_, var room) when room.StartsWith("/api/room/"):
                    if (!Admin(req))
                    {
                        await Reply(ctx, 401, new { message = "no session" });
                        break;
                    }

                    await Room(ctx, stream!, req.HttpMethod, room[10..]);
                    break;
                default:
                    await Reply(ctx, 404, new { message = "not found" });
                    break;
            }
        }
        catch (Exception e)
        {
            Log.Write($"{req.HttpMethod} {req.Url?.AbsolutePath} failed: {e.Message}");
            try
            {
                await Reply(ctx, 500, new { message = "internal error" }); // the log says which
            }
            catch (Exception)
            {
            }
        }
    }

    // An admin token lapses this long after its last use; the catalog logs in again by itself.
    static readonly TimeSpan TokenLife = TimeSpan.FromHours(12);

    bool Admin(HttpListenerRequest req)
    {
        if (req.Headers["Authorization"] is not { } auth || !auth.StartsWith("Bearer ", StringComparison.Ordinal)
            || !tokens.TryGetValue(auth[7..], out var used))
        {
            return false;
        }

        if (DateTime.UtcNow - used > TokenLife)
        {
            tokens.TryRemove(auth[7..], out _);
            return false;
        }

        tokens[auth[7..]] = DateTime.UtcNow;
        return true;
    }

    async Task Room(HttpListenerContext ctx, Broadcaster stream, string method, string path)
    {
        switch (method, path)
        {
            case ("GET", "broadcast"):
                await Reply(ctx, 200, new { is_active = stream.Hls.Active, url = stream.Hls.Active ? "hls" : "" });
                break;
            case ("POST", "broadcast/start"):
                if (stream.Hls.Start())
                {
                    await Reply(ctx, 204, null);
                }
                else
                {
                    await Reply(ctx, 422, new { message = "already broadcasting" });
                }

                break;
            case ("POST", "broadcast/stop"):
                await Reply(ctx, stream.Hls.Stop() ? 204 : 422, null);
                break;
            case ("GET", "viewers"):
                await Reply(ctx, 200, new { count = stream.ViewerCount });
                break;
            case ("GET", "screen"):
                await Reply(ctx, 200, new { width = stream.Screen.Width, height = stream.Screen.Height, rate = stream.Fps });
                break;
            case ("POST", "screen"):
                var size = await Body<ScreenSize>(ctx);
                if (size is null || size.Width <= 0 || size.Height <= 0)
                {
                    await Reply(ctx, 400, new { message = "width and height" });
                    break;
                }

                stream.Screen = (size.Width, size.Height);
                Log.Write($"screen {size.Width}x{size.Height}");
                await Reply(ctx, 200, new { width = size.Width, height = size.Height, rate = stream.Fps });
                break;
            case ("GET", "quality"):
                await Reply(ctx, 200, new { bitrate = stream.BitrateCap, network = stream.NetworkCap });
                break;
            case ("POST", "quality"):
                // {"bitrate": kbit/s}: the most this session sends, 0 for the settings' own
                var quality = await Body<QualityBody>(ctx);
                if (quality is null || quality.Bitrate < 0)
                {
                    await Reply(ctx, 400, new { message = "bitrate" });
                    break;
                }

                if (stream.BitrateCap != quality.Bitrate)
                {
                    stream.BitrateCap = quality.Bitrate;
                    Log.Write(quality.Bitrate > 0 ? $"bit rate at most {quality.Bitrate} kbit/s" : "bit rate of the settings");
                }

                await Reply(ctx, 200, new { bitrate = stream.BitrateCap });
                break;
            default:
                await Reply(ctx, 404, new { message = "not found" });
                break;
        }
    }

    async Task Offer(HttpListenerContext ctx, Broadcaster stream)
    {
        var offer = await Body<OfferBody>(ctx);
        if (offer is null || string.IsNullOrEmpty(offer.Sdp))
        {
            await Reply(ctx, 400, new { message = "sdp" });
            return;
        }

        var token = ViewerTokens.Valid(offer.Password, stream.Session, settings.AdminPassword, DateTimeOffset.UtcNow);
        var password = !token && Same(offer.Password, settings.ViewerPassword)
            && !Tuning.Read(settings.TuningFile, settings.Tuning).ViewerTokens;
        if (!token && !password)
        {
            await Reply(ctx, 401, new { message = "wrong password" });
            return;
        }

        // The addresses the browser may reach this server at: SERVER_IP, and the one it opened the page with
        // when that is an IP address (a name would need resolving; SERVER_IP covers those).
        var hosts = new List<string>(settings.ServerIps);
        if (IPAddress.TryParse(offer.Host, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
        {
            hosts.Insert(0, ip.ToString());
        }

        if (hosts.Count == 0)
        {
            await Reply(ctx, 500, new { message = "set SERVER_IP in docker-compose.yml" });
            return;
        }

        var answer = await stream.Answer(offer.Sdp, hosts, keys: password);
        await Reply(ctx, 200, new { sdp = answer, type = "answer" });
    }

    async Task File(HttpListenerContext ctx, string name, string type)
    {
        var bytes = await System.IO.File.ReadAllBytesAsync(Path.Combine(settings.WebRoot, name));
        ctx.Response.ContentType = type;
        ctx.Response.Headers["Cache-Control"] = "no-cache";
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    const int MaxBody = 256 * 1024; // a browser's offer, the biggest, is some 10 KB

    // The JSON sent, or null when it is not valid or too big (this also reads what comes before any login).
    static async Task<T?> Body<T>(HttpListenerContext ctx)
        where T : class
    {
        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        var buffer = new char[MaxBody + 1];
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30)); // a client that sends it drop by drop
        var length = await reader.ReadBlockAsync(buffer, limit.Token).AsTask().WaitAsync(limit.Token);
        if (length > MaxBody)
        {
            return null;
        }

        var text = new string(buffer, 0, length);
        try
        {
            return JsonSerializer.Deserialize<T>(text, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // The titles of a Blu-ray image, or a still or the sound of one. Only of the media's folder, as the discs opened.
    async Task BlurayCall(HttpListenerContext ctx, string path)
    {
        var query = System.Web.HttpUtility.ParseQueryString(ctx.Request.Url!.Query);
        var image = query["path"] ?? "";
        if (!image.StartsWith(settings.MediaPrefix) || image.Contains("/../") || !System.IO.File.Exists(image))
        {
            await Reply(ctx, 404, new { message = "no such image" });
            return;
        }

        if (path == "/api/bluray")
        {
            var titles = Bluray.Titles(image);
            await Reply(ctx, titles is null ? 404 : 200, titles ?? new { message = "not a Blu-ray" });
            return;
        }

        _ = uint.TryParse(query["playlist"], out var playlist);
        _ = double.TryParse(query["at"], System.Globalization.CultureInfo.InvariantCulture, out var at);
        byte[]? made;
        if (path == "/api/bluray/sound")
        {
            _ = double.TryParse(query["seconds"], System.Globalization.CultureInfo.InvariantCulture, out var seconds);
            _ = int.TryParse(query["rate"], out var rate);
            made = Bluray.Sound(image, playlist, Math.Max(0, at), Math.Clamp(seconds, 1, 1800), Math.Clamp(rate, 8000, 48000));
        }
        else
        {
            made = Bluray.Still(image, playlist, Math.Max(0, at));
        }

        if (made is null)
        {
            await Reply(ctx, 404, new { message = "nothing there" });
            return;
        }

        ctx.Response.ContentType = path == "/api/bluray/sound" ? "application/octet-stream" : "image/jpeg";
        ctx.Response.ContentLength64 = made.Length;
        await ctx.Response.OutputStream.WriteAsync(made);
        ctx.Response.Close();
    }

    static async Task Reply(HttpListenerContext ctx, int status, object? body)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.Headers["Cache-Control"] = "no-store";
        if (body is not null)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(body, Json);
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
        }

        ctx.Response.Close();
    }

    static bool Same(string? a, string b) =>
        a is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    sealed record Login(string? Username, string? Password);

    sealed record ScreenSize(int Width, int Height);

    sealed record QualityBody(int Bitrate);

    sealed record OfferBody(string? Sdp, string? Password, string? Host);
}
