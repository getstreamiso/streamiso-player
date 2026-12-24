using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StreamIso.Player;

/// <summary>
/// The player's web port (PLAYER_PORT outside the container):
///   GET  /                      the stream page (www/index.html), opened in the catalog's iframe as
///                               /?usr=...&amp;pwd=...&amp;cast=1; it speaks the postMessage bridge
///                               the player page expects (docs/API.md, "The video stream")
///   POST /api/webrtc/offer      {sdp, password, host} -> {sdp}: one WebRTC viewer. Open to any origin
///                               (CORS), for the TV apps' own client
/// and the admin calls the catalog uses (catalog/internal/adapters/playerapi), as Neko's API had them:
///   POST /api/login             {username, password} -> {token}, with the admin password (see Secrets)
///   GET  /api/room/broadcast    {is_active, url}; POST .../start, .../stop: HLS in HLS_DIR
///   GET  /api/room/screen       {width, height, rate}; POST: the largest picture sent
/// </summary>
sealed class Web
{
    readonly Settings settings;
    readonly Broadcaster stream;
    readonly ConcurrentDictionary<string, DateTime> tokens = new();
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Web(Settings settings, Broadcaster stream)
    {
        this.settings = settings;
        this.stream = stream;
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

                _ = Task.Run(() => Handle(ctx));
            }
        });
    }

    async Task Handle(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        try
        {
            if (req.Url!.AbsolutePath == "/api/webrtc/offer")
            {
                // The TV apps run from a packaged page (origin "null") and post the offer themselves. The
                // viewer password guards it, as it guards the stream page anyone on the network can open.
                ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
            }

            switch (req.HttpMethod, req.Url!.AbsolutePath)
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
                    await Offer(ctx);
                    break;
                case ("POST", "/api/login"):
                    var login = await Body<Login>(ctx);
                    if (settings.AdminPassword != "" && Same(login?.Password, settings.AdminPassword))
                    {
                        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
                        tokens[token] = DateTime.UtcNow;
                        await Reply(ctx, 200, new { id = "streamiso", token, profile = new { name = login!.Username, is_admin = true } });
                    }
                    else
                    {
                        await Reply(ctx, 401, new { message = "invalid username or password" });
                    }

                    break;
                case (_, var path) when path.StartsWith("/api/room/"):
                    if (req.Headers["Authorization"] is not { } auth || !auth.StartsWith("Bearer ") || !tokens.ContainsKey(auth[7..]))
                    {
                        await Reply(ctx, 401, new { message = "no session" });
                        break;
                    }

                    await Room(ctx, req.HttpMethod, path[10..]);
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
                await Reply(ctx, 500, new { message = e.Message });
            }
            catch (Exception)
            {
            }
        }
    }

    async Task Room(HttpListenerContext ctx, string method, string path)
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
            case ("GET", "screen"):
                await Reply(ctx, 200, new { width = stream.Screen.Width, height = stream.Screen.Height, rate = settings.Tuning.Fps });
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
                await Reply(ctx, 200, new { width = size.Width, height = size.Height, rate = settings.Tuning.Fps });
                break;
            default:
                await Reply(ctx, 404, new { message = "not found" });
                break;
        }
    }

    async Task Offer(HttpListenerContext ctx)
    {
        var offer = await Body<OfferBody>(ctx);
        if (offer is null || string.IsNullOrEmpty(offer.Sdp))
        {
            await Reply(ctx, 400, new { message = "sdp" });
            return;
        }

        if (!Same(offer.Password, settings.ViewerPassword) && !(settings.AdminPassword != "" && Same(offer.Password, settings.AdminPassword)))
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

        var answer = await stream.Answer(offer.Sdp, hosts);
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

    static async Task<T?> Body<T>(HttpListenerContext ctx)
        where T : class
    {
        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        var text = await reader.ReadToEndAsync();
        try
        {
            return JsonSerializer.Deserialize<T>(text, Json);
        }
        catch (JsonException)
        {
            return null;
        }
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

    sealed record OfferBody(string? Sdp, string? Password, string? Host);
}
