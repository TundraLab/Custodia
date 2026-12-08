using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
var port = Environment.GetEnvironmentVariable("PORT") ?? "8787";
var maxHosts = int.TryParse(Environment.GetEnvironmentVariable("MAX_HOSTS"), out var mh) ? mh : 500;
var maxClients = int.TryParse(Environment.GetEnvironmentVariable("MAX_CLIENTS"), out var mc) ? mc : 2000;

builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var app = builder.Build();
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(25)
});

var hosts = new ConcurrentDictionary<string, WebSocket>(StringComparer.Ordinal);
var clients = new ConcurrentDictionary<string, WebSocket>(StringComparer.Ordinal);
var socketSendLocks = new ConcurrentDictionary<WebSocket, SemaphoreSlim>();
var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

var assetsDir = Path.Combine(AppContext.BaseDirectory, "assets");
var iconBytes = File.Exists(Path.Combine(assetsDir, "logo_c.png"))
    ? File.ReadAllBytes(Path.Combine(assetsDir, "logo_c.png"))
    : [];
var svgBytes = File.Exists(Path.Combine(assetsDir, "logo_c.svg"))
    ? File.ReadAllBytes(Path.Combine(assetsDir, "logo_c.svg"))
    : [];

app.MapGet("/", () => Results.Content(GetVerificationPageHtml(), "text/html; charset=utf-8"));
app.MapGet("/status", () => Results.Redirect("/", permanent: false));

app.MapGet("/favicon.ico", (HttpResponse resp) =>
{
    if (iconBytes.Length == 0) return Results.NotFound();
    resp.Headers.CacheControl = "public, max-age=86400";
    return Results.File(iconBytes, "image/png");
});

app.MapGet("/assets/logo_c.png", (HttpResponse resp) =>
{
    if (iconBytes.Length == 0) return Results.NotFound();
    resp.Headers.CacheControl = "public, max-age=86400";
    return Results.File(iconBytes, "image/png");
});

app.MapGet("/assets/logo_c.svg", (HttpResponse resp) =>
{
    if (svgBytes.Length == 0) return Results.NotFound();
    resp.Headers.CacheControl = "public, max-age=86400";
    return Results.File(svgBytes, "image/svg+xml");
});

app.MapGet("/health", () => Results.Ok(new
{
    ok = true,
    service = "custodia",
    utc = DateTimeOffset.UtcNow
}));

app.Map("/ws/host", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    if (hosts.Count >= maxHosts)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        return;
    }

    using var ws = await context.WebSockets.AcceptWebSocketAsync();
    socketSendLocks.TryAdd(ws, new SemaphoreSlim(1, 1));
    string? registeredHostId = null;

    try
    {
        await ReceiveTextFramesAsync(ws, context.RequestAborted, async rawJson =>
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var type = GetString(root, "type");
            var hostId = GetString(root, "hostId");
            var deviceId = GetString(root, "deviceId");

            switch (type)
            {
                case "host.hello":
                {
                    if (!string.IsNullOrWhiteSpace(hostId) && hostId.Length <= 128)
                    {
                        registeredHostId = hostId;
                        hosts[hostId] = ws;
                    }
                    break;
                }
                case "ping":
                {
                    var pong = JsonSerializer.Serialize(new { type = "pong", hostId }, jsonOptions);
                    await SendTextAsync(ws, pong, socketSendLocks, context.RequestAborted);
                    break;
                }
                case "pair.register":
                    break;
                case "pair.scan.ack":
                case "pair.response":
                case "command.response":
                {
                    if (!string.IsNullOrWhiteSpace(hostId) && !string.IsNullOrWhiteSpace(deviceId))
                    {
                        var key = ClientKey(hostId, deviceId);
                        if (clients.TryGetValue(key, out var clientWs) && clientWs.State == WebSocketState.Open)
                        {
                            await SendTextAsync(clientWs, rawJson, socketSendLocks, context.RequestAborted);
                        }
                    }
                    break;
                }
            }
        });
    }
    finally
    {
        if (!string.IsNullOrWhiteSpace(registeredHostId) &&
            hosts.TryGetValue(registeredHostId, out var current) &&
            ReferenceEquals(current, ws))
        {
            hosts.TryRemove(registeredHostId, out _);
        }

        socketSendLocks.TryRemove(ws, out _);
    }
});

app.Map("/ws/client", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    if (clients.Count >= maxClients)
    {
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        return;
    }

    using var ws = await context.WebSockets.AcceptWebSocketAsync();
    socketSendLocks.TryAdd(ws, new SemaphoreSlim(1, 1));
    var registeredKeys = new ConcurrentBag<string>();

    try
    {
        await ReceiveTextFramesAsync(ws, context.RequestAborted, async rawJson =>
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            var type = GetString(root, "type");
            var hostId = GetString(root, "hostId");
            var deviceId = GetString(root, "deviceId");

            if (string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(deviceId) ||
                hostId.Length > 128 || deviceId.Length > 128)
            {
                return;
            }

            var key = ClientKey(hostId, deviceId);
            clients[key] = ws;
            registeredKeys.Add(key);

            if (type == "ping")
            {
                var pong = JsonSerializer.Serialize(new { type = "pong", hostId, deviceId }, jsonOptions);
                await SendTextAsync(ws, pong, socketSendLocks, context.RequestAborted);
                return;
            }

            if (!hosts.TryGetValue(hostId, out var hostWs) || hostWs.State != WebSocketState.Open)
            {
                var responseType = type switch
                {
                    "pair.scan" => "pair.scan.ack",
                    "pair.request" => "pair.response",
                    _ => "command.response"
                };

                var errorJson = JsonSerializer.Serialize(new
                {
                    type = responseType,
                    hostId,
                    deviceId,
                    error = "Target computer is currently offline."
                }, jsonOptions);
                await SendTextAsync(ws, errorJson, socketSendLocks, context.RequestAborted);
                return;
            }

            await SendTextAsync(hostWs, rawJson, socketSendLocks, context.RequestAborted);
        });
    }
    finally
    {
        foreach (var key in registeredKeys)
        {
            if (clients.TryGetValue(key, out var current) && ReferenceEquals(current, ws))
            {
                clients.TryRemove(key, out _);
            }
        }

        socketSendLocks.TryRemove(ws, out _);
    }
});

app.Run();

static string ClientKey(string hostId, string deviceId) => $"{hostId}|{deviceId}";

static string? GetString(JsonElement obj, string propName) =>
    obj.TryGetProperty(propName, out var prop) && prop.ValueKind == JsonValueKind.String
        ? prop.GetString()
        : null;

static async Task ReceiveTextFramesAsync(
    WebSocket ws,
    CancellationToken ct,
    Func<string, Task> onMessage)
{
    var buffer = new byte[16 * 1024];
    using var ms = new MemoryStream();
    var windowStart = DateTimeOffset.UtcNow;
    var windowCount = 0;

    while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
    {
        ms.SetLength(0);
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closed", CancellationToken.None);
                }
                return;
            }

            ms.Write(buffer, 0, result.Count);
            if (ms.Length > 64 * 1024)
            {
                await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Payload limit exceeded", CancellationToken.None);
                return;
            }
        }
        while (!result.EndOfMessage);

        var now = DateTimeOffset.UtcNow;
        if ((now - windowStart).TotalSeconds >= 10)
        {
            windowStart = now;
            windowCount = 0;
        }

        if (++windowCount > 80)
        {
            await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Rate limit exceeded", CancellationToken.None);
            return;
        }

        if (result.MessageType == WebSocketMessageType.Text)
        {
            var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            await onMessage(text);
        }
    }
}

static async Task SendTextAsync(
    WebSocket ws,
    string text,
    ConcurrentDictionary<WebSocket, SemaphoreSlim> locks,
    CancellationToken ct)
{
    if (ws.State != WebSocketState.Open)
    {
        return;
    }

    var gate = locks.GetOrAdd(ws, _ => new SemaphoreSlim(1, 1));
    await gate.WaitAsync(ct);
    try
    {
        if (ws.State == WebSocketState.Open)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        }
    }
    finally
    {
        gate.Release();
    }
}

static string GetVerificationPageHtml() => """
<!DOCTYPE html>
<html lang="pt-BR">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Custódia · Conexão Segura</title>
  <link rel="icon" type="image/svg+xml" href="/assets/logo_c.svg" />
  <link rel="icon" type="image/png" href="/assets/logo_c.png" />
  <style>
    :root {
      color-scheme: dark;
      --m3-surface: #111318;
      --m3-surface-low: #171A1F;
      --m3-surface-container: rgba(29, 32, 36, 0.84);
      --m3-surface-high: rgba(40, 42, 47, 0.86);
      --m3-primary: #A8C7FA;
      --m3-primary-hover: #B9D2FB;
      --m3-on-primary: #062E6F;
      --m3-secondary-container: #374955;
      --m3-on-surface: #E2E2E9;
      --m3-on-surface-variant: #C4C6D0;
      --m3-on-surface-muted: #9296A4;
      --m3-outline-variant: rgba(168, 199, 250, 0.14);
      --m3-success: #6DD58C;
    }
    * { box-sizing: border-box; }
    body {
      position: relative;
      margin: 0;
      min-height: 100vh;
      background-color: var(--m3-surface);
      color: var(--m3-on-surface);
      font-family: "Inter", system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif;
      display: flex;
      align-items: center;
      justify-content: center;
      padding: clamp(14px, 2.2vw, 28px);
      line-height: 1.6;
      overflow-x: hidden;
    }
    body::after {
      content: "";
      position: fixed;
      inset: 0;
      pointer-events: none;
      z-index: 2;
      opacity: 0.22;
      mix-blend-mode: soft-light;
      background-image: url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='260' height='260' viewBox='0 0 260 260'%3E%3Cfilter id='paperNoise'%3E%3CfeTurbulence type='fractalNoise' baseFrequency='0.14' numOctaves='4' stitchTiles='stitch'/%3E%3CfeColorMatrix type='saturate' values='0'/%3E%3C/filter%3E%3Crect width='260' height='260' filter='url(%23paperNoise)' opacity='1'/%3E%3C/svg%3E");
      background-repeat: repeat;
      background-size: 260px 260px;
    }
    .hero-backdrop-banner {
      position: fixed;
      inset: 0;
      pointer-events: none;
      z-index: 0;
      overflow: hidden;
      background:
        radial-gradient(ellipse 80% 70% at 15% 15%, rgba(168, 199, 250, 0.16), transparent 65%),
        radial-gradient(ellipse 70% 75% at 88% 35%, rgba(55, 73, 85, 0.55), transparent 70%),
        linear-gradient(180deg, var(--m3-surface-low) 0%, var(--m3-surface) 100%);
    }
    .hero-backdrop-glow {
      position: absolute;
      inset: 0;
      background: radial-gradient(circle at 60% 50%, rgba(168, 199, 250, 0.08), transparent 58%);
    }
    .hero-backdrop-shield {
      position: absolute;
      right: -5%;
      top: -10%;
      width: clamp(420px, 46vw, 760px);
      height: auto;
      transform: rotate(-8deg);
    }
    .hero-backdrop-glyph {
      position: absolute;
      left: -4%;
      bottom: -16%;
      width: clamp(320px, 34vw, 540px);
      height: auto;
    }
    .shell {
      position: relative;
      z-index: 1;
      width: 100%;
      max-width: 1280px;
      min-height: calc(100vh - clamp(28px, 4.4vw, 56px));
      background: rgba(23, 26, 31, 0.52);
      backdrop-filter: blur(14px);
      -webkit-backdrop-filter: blur(14px);
      border: 1px solid var(--m3-outline-variant);
      border-radius: 28px;
      padding: clamp(22px, 3.4vw, 46px);
      display: flex;
      flex-direction: column;
      justify-content: space-between;
      box-shadow: 0 24px 64px rgba(0, 0, 0, 0.45);
    }
    .topbar {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: 16px;
      flex-wrap: wrap;
    }
    .brand {
      display: flex;
      align-items: center;
      gap: 14px;
    }
    .brand img {
      width: 48px;
      height: 48px;
      border-radius: 13px;
      display: block;
      box-shadow: 0 8px 22px rgba(0, 113, 253, 0.25);
    }
    .brand-title {
      font-size: 20px;
      font-weight: 700;
      letter-spacing: -0.01em;
    }
    .brand-sub {
      font-size: 13px;
      color: var(--m3-on-surface-muted);
    }
    .lang-btn {
      background: var(--m3-surface-high);
      color: var(--m3-on-surface);
      border: 1px solid var(--m3-outline-variant);
      border-radius: 20px;
      padding: 8px 16px;
      font-size: 13px;
      font-weight: 600;
      cursor: pointer;
      transition: border-color 0.18s ease, background 0.18s ease;
    }
    .lang-btn:hover {
      border-color: var(--m3-primary);
      background: rgba(55, 73, 85, 0.72);
    }
    .hero-grid {
      display: grid;
      grid-template-columns: 1.08fr 1fr;
      gap: clamp(24px, 4vw, 56px);
      align-items: center;
      margin: clamp(28px, 5vh, 52px) 0;
    }
    .headline {
      margin: 0 0 16px;
      font-size: clamp(28px, 3.6vw, 46px);
      font-weight: 750;
      line-height: 1.15;
      letter-spacing: -0.02em;
    }
    .lead {
      margin: 0 0 28px;
      font-size: clamp(15px, 1.35vw, 17px);
      color: var(--m3-on-surface-variant);
      max-width: 540px;
    }
    .cta-row {
      display: flex;
      flex-wrap: wrap;
      gap: 12px;
      align-items: center;
    }
    a.cta-primary {
      display: inline-flex;
      align-items: center;
      gap: 8px;
      background: var(--m3-primary);
      color: var(--m3-on-primary);
      font-weight: 600;
      font-size: 14px;
      padding: 12px 22px;
      border-radius: 24px;
      text-decoration: none;
      transition: transform 0.15s ease, background 0.15s ease;
    }
    a.cta-primary:hover {
      background: var(--m3-primary-hover);
      transform: translateY(-1px);
    }
    .cards-stack {
      display: grid;
      gap: 14px;
    }
    .info-card {
      background: var(--m3-surface-container);
      border: 1px solid rgba(255, 255, 255, 0.06);
      border-radius: 18px;
      padding: 18px 20px;
      display: flex;
      gap: 14px;
      align-items: flex-start;
    }
    .icon-box {
      width: 38px;
      height: 38px;
      border-radius: 12px;
      background: rgba(168, 199, 250, 0.14);
      color: var(--m3-primary);
      display: grid;
      place-items: center;
      flex-shrink: 0;
      margin-top: 2px;
    }
    .icon-box.safe {
      background: rgba(109, 213, 140, 0.14);
      color: var(--m3-success);
    }
    .card-title {
      margin: 0 0 4px;
      font-size: 15px;
      font-weight: 600;
      color: var(--m3-on-surface);
    }
    .card-desc {
      margin: 0;
      font-size: 13.5px;
      color: var(--m3-on-surface-variant);
    }
    .footer {
      display: flex;
      justify-content: space-between;
      align-items: center;
      flex-wrap: wrap;
      gap: 12px;
      padding-top: 18px;
      border-top: 1px solid rgba(255, 255, 255, 0.08);
      font-size: 13px;
      color: var(--m3-on-surface-muted);
    }
    .footer a {
      color: var(--m3-primary);
      text-decoration: none;
    }
    .footer a:hover { text-decoration: underline; }
    @media (max-width: 880px) {
      .hero-grid {
        grid-template-columns: 1fr;
        margin: 26px 0;
      }
      .shell {
        min-height: calc(100vh - 28px);
      }
      .hero-backdrop-shield {
        width: 280px;
        right: -14%;
        top: -4%;
      }
    }
  </style>
</head>
<body>
  <div class="hero-backdrop-banner" aria-hidden="true">
    <div class="hero-backdrop-glow"></div>
    <svg class="hero-backdrop-shield" viewBox="0 0 24 24" fill="none">
      <path fill="#A8C7FA" fill-opacity="0.06" d="M12 2.6L19.4 6.1V13.2L12 21.4L4.6 13.2V6.1Z" />
      <path stroke="#A8C7FA" stroke-opacity="0.18" stroke-width="0.45" stroke-linecap="round" stroke-linejoin="round" d="M12 2.6L19.4 6.1V13.2L12 21.4L4.6 13.2V6.1Z" />
      <path stroke="#A8C7FA" stroke-opacity="0.16" stroke-width="0.45" stroke-linecap="round" stroke-linejoin="round" d="M10.8 11.4A2 2 0 1 1 13.2 11.4L14 15.8H10Z" />
    </svg>
    <svg class="hero-backdrop-glyph" viewBox="0 0 24 24">
      <path fill="#A8C7FA" fill-opacity="0.05" d="M 18.28,1.97 L 22.03,5.72 L 18.84,9.00 L 16.12,6.28 L 9.28,6.28 L 6.28,9.28 L 6.28,14.72 L 9.28,17.72 L 16.12,17.72 L 18.84,15.00 L 22.03,18.28 L 18.28,22.03 L 7.12,22.03 L 1.69,16.59 L 1.69,7.41 L 7.12,1.97 Z M 10.91,10.69 L 11.90,11.69 Q 12.17,11.95 11.90,12.22 L 10.91,13.21 Q 10.64,13.48 10.38,13.21 L 9.38,12.22 Q 9.12,11.95 9.38,11.69 L 10.38,10.69 Q 10.64,10.43 10.91,10.69 Z" />
      <path fill="#A8C7FA" fill-opacity="0.08" d="M 14.72,9.84 L 20.44,9.84 L 22.31,12.00 L 20.44,14.16 L 14.72,14.16 L 12.84,12.00 Z" />
    </svg>
  </div>

  <div class="shell">
    <header class="topbar">
      <div class="brand">
        <img src="/assets/logo_c.png" alt="Custódia" />
        <div>
          <div class="brand-title">Custódia</div>
          <div class="brand-sub" id="brandSub">Seus arquivos. Sempre seguros.</div>
        </div>
      </div>
      <button class="lang-btn" id="langToggle" type="button">English</button>
    </header>

    <section class="hero-grid">
      <div>
        <h1 class="headline" id="headline">Seu computador e seu celular em sintonia.</h1>
        <p class="lead" id="lead">
          Este é o endereço oficial que conecta o aplicativo Custódia no seu celular ao seu computador. Ele apenas entrega os comandos que você envia, de forma silenciosa e segura.
        </p>
        <div class="cta-row">
          <a class="cta-primary" id="siteLink" href="https://custodia.tundralab.com.br" target="_blank" rel="noopener">
            Conhecer o Custódia
          </a>
        </div>
      </div>

      <div class="cards-stack">
        <article class="info-card">
          <div class="icon-box safe">
            <svg width="20" height="20" viewBox="0 0 24 24" fill="currentColor">
              <path d="M12 1L3 5v6c0 5.55 3.84 10.74 9 12 5.16-1.26 9-6.45 9-12V5l-9-4zm-2 16l-4-4 1.41-1.41L10 14.17l6.59-6.59L18 9l-8 8z"/>
            </svg>
          </div>
          <div>
            <h2 class="card-title" id="c1Title">Seus arquivos continuam só seus</h2>
            <p class="card-desc" id="c1Desc">Fotos, documentos, pastas e sua conta Google vão direto do computador para o Google Drive. Nada passa nem fica salvo por aqui.</p>
          </div>
        </article>

        <article class="info-card">
          <div class="icon-box">
            <svg width="20" height="20" viewBox="0 0 24 24" fill="currentColor">
              <path d="M12 4V1L8 5l4 4V6c3.31 0 6 2.69 6 6 0 1.01-.25 1.97-.7 2.8l1.46 1.46A7.93 7.93 0 0 0 20 12c0-4.42-3.58-8-8-8zm0 14c-3.31 0-6-2.69-6-6 0-1.01.25-1.97.7-2.8L5.24 7.74A7.93 7.93 0 0 0 4 12c0 4.42 3.58 8 8 8v3l4-4-4-4v3z"/>
            </svg>
          </div>
          <div>
            <h2 class="card-title" id="c2Title">Só responde ao que você pedir</h2>
            <p class="card-desc" id="c2Desc">Quando você toca no aplicativo para sincronizar ou pausar uma pasta, seu computador recebe o pedido na hora.</p>
          </div>
        </article>

        <article class="info-card">
          <div class="icon-box">
            <svg width="20" height="20" viewBox="0 0 24 24" fill="currentColor">
              <path d="M18 8h-1V6c0-2.76-2.24-5-5-5S7 3.24 7 6v2H6c-1.1 0-2 .9-2 2v10c0 1.1.9 2 2 2h12c1.1 0 2-.9 2-2V10c0-1.1-.9-2-2-2zm-6 9c-1.1 0-2-.9-2-2s.9-2 2-2 2 .9 2 2-.9 2-2 2zm3.1-9H8.9V6c0-1.71 1.39-3.1 3.1-3.1 1.71 0 3.1 1.39 3.1 3.1v2z"/>
            </svg>
          </div>
          <div>
            <h2 class="card-title" id="c3Title">Você escolhe quem tem acesso</h2>
            <p class="card-desc" id="c3Desc">O uso pelo celular é totalmente opcional e só funciona entre os aparelhos que você mesmo conectar na sua tela.</p>
          </div>
        </article>
      </div>
    </section>

    <footer class="footer">
      <span id="footerLeft">Custódia · TundraLab</span>
      <a href="https://custodia.tundralab.com.br" id="footerSiteLink" target="_blank" rel="noopener">custodia.tundralab.com.br</a>
    </footer>
  </div>

  <script>
    const i18n = {
      pt: {
        toggle: "English",
        brandSub: "Seus arquivos. Sempre seguros.",
        headline: "Seu computador e seu celular em sintonia.",
        lead: "Este é o endereço oficial que conecta o aplicativo Custódia no seu celular ao seu computador. Ele apenas entrega os comandos que você envia, de forma silenciosa e segura.",
        siteLink: "Conhecer o Custódia",
        c1Title: "Seus arquivos continuam só seus",
        c1Desc: "Fotos, documentos, pastas e sua conta Google vão direto do computador para o Google Drive. Nada passa nem fica salvo por aqui.",
        c2Title: "Só responde ao que você pedir",
        c2Desc: "Quando você toca no aplicativo para sincronizar ou pausar uma pasta, seu computador recebe o pedido na hora.",
        c3Title: "Você escolhe quem tem acesso",
        c3Desc: "O uso pelo celular é totalmente opcional e só funciona entre os aparelhos que você mesmo conectar na sua tela."
      },
      en: {
        toggle: "Português",
        brandSub: "Your files. Always safe.",
        headline: "Your computer and phone in sync.",
        lead: "This is the official address that links the Custódia app on your phone to your computer. It quietly delivers your actions without ever storing your data.",
        siteLink: "Explore Custódia",
        c1Title: "Your files stay yours",
        c1Desc: "Photos, documents, folders, and your Google account move directly between your PC and Google Drive. Nothing is kept here.",
        c2Title: "Only follows what you choose",
        c2Desc: "Whenever you tap sync or pause a folder from your phone, your computer receives that request right away.",
        c3Title: "You decide who connects",
        c3Desc: "Mobile control is completely optional and only works between devices you pair directly from your screen."
      }
    };

    let lang = (navigator.language || "pt").toLowerCase().startsWith("en") ? "en" : "pt";

    function applyLang() {
      const t = i18n[lang];
      document.documentElement.lang = lang === "pt" ? "pt-BR" : "en";
      document.getElementById("langToggle").textContent = t.toggle;
      document.getElementById("brandSub").textContent = t.brandSub;
      document.getElementById("headline").textContent = t.headline;
      document.getElementById("lead").textContent = t.lead;
      document.getElementById("siteLink").textContent = t.siteLink;
      document.getElementById("c1Title").textContent = t.c1Title;
      document.getElementById("c1Desc").textContent = t.c1Desc;
      document.getElementById("c2Title").textContent = t.c2Title;
      document.getElementById("c2Desc").textContent = t.c2Desc;
      document.getElementById("c3Title").textContent = t.c3Title;
      document.getElementById("c3Desc").textContent = t.c3Desc;
    }

    document.getElementById("langToggle").addEventListener("click", () => {
      lang = lang === "pt" ? "en" : "pt";
      applyLang();
    });

    applyLang();
  </script>
</body>
</html>
""";

