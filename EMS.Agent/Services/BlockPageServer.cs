using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Web;
using EMS.Agent.Branding;
using EMS.Agent.Helpers;

namespace EMS.Agent.Services;

/// <summary>
/// A tiny loopback web server that serves the branded "The Lance Endpoint"
/// login &amp; internet-blocked page while the require-login policy holds a session.
/// Browsers reach it via the system proxy (and 127.0.0.1 is reachable even while
/// the firewall blocks the internet). Supports signing in directly on the web
/// page (POST /__login) or opening the desktop sign-in window (/ __signin),
/// and renders over HTTPS (CONNECT) using the machine-trusted block-page CA
/// when available.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class BlockPageServer
{
    public const int Port = 47624;
    private const int MaxBodyBytes = 16 * 1024;

    private readonly ILogger _logger;
    private readonly IActivationStore? _activationStore;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly BlockCertificateService _certs;
    private readonly int _port;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    public BlockPageServer(
        ILogger logger,
        IActivationStore? activationStore = null,
        IServiceScopeFactory? scopeFactory = null,
        int port = Port)
    {
        _logger = logger;
        _activationStore = activationStore;
        _scopeFactory = scopeFactory;
        _port = port;
        _certs = new BlockCertificateService(logger, readOnly: true);
    }

    public int ListeningPort => (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? _port;

    public void Start()
    {
        if (_listener is not null)
        {
            return;
        }

        try
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start();
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
            _logger.LogInformation("Block page server started on 127.0.0.1:{Port}.", ListeningPort);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not start the block page server.");
            _listener = null;
        }
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
            _listener?.Stop();
        }
        catch { /* best-effort */ }
        finally
        {
            _listener = null;
            _cts = null;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _listener is not null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(token);
                _ = Task.Run(() => HandleAsync(client), token);
            }
            catch (OperationCanceledException) { break; }
            catch { /* listener stopped */ break; }
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                Stream stream = client.GetStream();

                var req = await ReadHttpRequestAsync(stream);
                if (req is null)
                {
                    return;
                }

                if (req.Method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    var host = ExtractConnectHost(req.Target);
                    var leaf = _certs.GetLeafForHost(host);
                    if (leaf is null)
                    {
                        return;
                    }

                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"));
                    await stream.FlushAsync();

                    var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                    await ssl.AuthenticateAsServerAsync(leaf, clientCertificateRequired: false, checkCertificateRevocation: false);
                    stream = ssl;

                    req = await ReadHttpRequestAsync(stream);
                    if (req is null)
                    {
                        return;
                    }
                }

                await ProcessHttpRequestAsync(stream, req);
            }
        }
        catch { /* per-connection best-effort */ }
    }

    private async Task ProcessHttpRequestAsync(Stream stream, ParsedHttpRequest req)
    {
        var path = ExtractPath(req.Target);

        if (path.StartsWith("/__signin", StringComparison.OrdinalIgnoreCase))
        {
            LaunchActivation();
            await WriteResponseAsync(stream,
                BuildInfoPage(
                    "Opening sign-in…",
                    "Complete sign-in in The Lance Endpoint window to restore internet access.",
                    showBackLink: true));
            return;
        }

        if (path.StartsWith("/__login", StringComparison.OrdinalIgnoreCase)
            && req.Method.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            await HandleLoginSubmitAsync(stream, req.Body);
            return;
        }

        var savedLicense = ResolveLicenseKey(null);
        await WriteResponseAsync(stream, BuildLoginPage(
            identifier: string.Empty,
            errorMessage: null,
            needsLicenseInput: string.IsNullOrWhiteSpace(savedLicense)));
    }

    private async Task HandleLoginSubmitAsync(Stream stream, string body)
    {
        var form = HttpUtility.ParseQueryString(body ?? string.Empty);
        var identifier = (form["identifier"] ?? string.Empty).Trim();
        var password = form["password"] ?? string.Empty;
        var postedLicense = (form["licenseKey"] ?? string.Empty).Trim();
        var licenseKey = ResolveLicenseKey(postedLicense);
        var needsLicense = string.IsNullOrWhiteSpace(licenseKey);

        if (_scopeFactory is null)
        {
            LaunchActivation();
            await WriteResponseAsync(stream, BuildLoginPage(
                identifier,
                "Please sign in using the desktop sign-in window.",
                needsLicense));
            return;
        }

        if (needsLicense)
        {
            LaunchActivation();
            await WriteResponseAsync(stream, BuildLoginPage(
                identifier,
                "Enter your organization license key or use the desktop activation window.",
                needsLicenseInput: true));
            return;
        }

        if (string.IsNullOrWhiteSpace(identifier) || string.IsNullOrWhiteSpace(password))
        {
            await WriteResponseAsync(stream, BuildLoginPage(
                identifier,
                "Enter your employee code or email address and password.",
                needsLicenseInput: false));
            return;
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var loginService = scope.ServiceProvider.GetRequiredService<IActivationLoginService>();
            var result = await loginService.LoginAndActivateAsync(identifier, password, licenseKey!);
            if (result.Success)
            {
                await WriteResponseAsync(stream, BuildSuccessPage());
                return;
            }

            await WriteResponseAsync(stream, BuildLoginPage(
                identifier,
                result.Message,
                needsLicenseInput: false));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Browser block-page sign-in failed.");
            await WriteResponseAsync(stream, BuildLoginPage(
                identifier,
                "Could not verify credentials right now. Please try again.",
                needsLicenseInput: false));
        }
    }

    private string? ResolveLicenseKey(string? postedLicense)
    {
        var saved = _activationStore?.LicenseKey();
        if (!string.IsNullOrWhiteSpace(saved))
        {
            return saved.Trim();
        }

        var bundled = LicenseKeyFile.Read();
        if (!string.IsNullOrWhiteSpace(bundled))
        {
            return bundled.Trim();
        }

        return string.IsNullOrWhiteSpace(postedLicense) ? null : postedLicense.Trim();
    }

    private static async Task<ParsedHttpRequest?> ReadHttpRequestAsync(Stream stream)
    {
        using var bufferMs = new MemoryStream();
        var chunk = new byte[4096];
        var headerEnd = -1;

        while (bufferMs.Length < 32 * 1024)
        {
            var read = await stream.ReadAsync(chunk);
            if (read <= 0)
            {
                break;
            }

            bufferMs.Write(chunk, 0, read);
            headerEnd = FindHeaderEnd(bufferMs.GetBuffer(), (int)bufferMs.Length);
            if (headerEnd >= 0)
            {
                break;
            }
        }

        if (headerEnd < 0)
        {
            return null;
        }

        var allBytes = bufferMs.GetBuffer();
        var totalRead = (int)bufferMs.Length;
        var headerText = Encoding.ASCII.GetString(allBytes, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        var firstLine = lines.Length > 0 ? lines[0] : string.Empty;
        var parts = firstLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        var contentLength = 0;
        foreach (var line in lines.Skip(1))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
                break;
            }
        }

        contentLength = Math.Clamp(contentLength, 0, MaxBodyBytes);
        var bodyStart = headerEnd + 4;
        var alreadyHave = Math.Max(0, totalRead - bodyStart);

        using var bodyMs = new MemoryStream();
        if (alreadyHave > 0)
        {
            bodyMs.Write(allBytes, bodyStart, Math.Min(alreadyHave, contentLength));
        }

        while (bodyMs.Length < contentLength)
        {
            var toRead = (int)Math.Min(chunk.Length, contentLength - bodyMs.Length);
            var read = await stream.ReadAsync(chunk.AsMemory(0, toRead));
            if (read <= 0)
            {
                break;
            }
            bodyMs.Write(chunk, 0, read);
        }

        var body = bodyMs.Length > 0 ? Encoding.UTF8.GetString(bodyMs.ToArray()) : string.Empty;
        return new ParsedHttpRequest(parts[0], parts[1], body);
    }

    private static int FindHeaderEnd(byte[] buffer, int length)
    {
        for (var i = 0; i <= length - 4; i++)
        {
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static string ExtractConnectHost(string target)
    {
        var colon = target.LastIndexOf(':');
        var host = colon > 0 ? target[..colon] : target;
        return host.Trim('[', ']');
    }

    private static string ExtractPath(string target)
    {
        if (Uri.TryCreate(target, UriKind.Absolute, out var abs))
        {
            return abs.AbsolutePath;
        }
        var q = target.IndexOf('?');
        return q >= 0 ? target[..q] : target;
    }

    private static async Task WriteResponseAsync(Stream stream, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var header =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {bytes.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    internal static void LaunchActivation()
    {
        try
        {
            if (ActivationInstance.IsOpen())
            {
                ActivationInstance.BringToFront();
                return;
            }
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                Process.Start(new ProcessStartInfo(exe, "--login") { UseShellExecute = false });
            }
        }
        catch { /* best-effort */ }
    }

    private static string BuildLoginPage(string identifier, string? errorMessage, bool needsLicenseInput)
    {
        var logo = BrandingAssets.LogoWhiteDataUri();
        var img = string.IsNullOrEmpty(logo)
            ? ""
            : $"<img src=\"{logo}\" alt=\"The Lance\" style=\"width:96px;height:96px;margin-bottom:6px\"/>";
        var encodedId = WebUtility.HtmlEncode(identifier);
        var errorBanner = string.IsNullOrWhiteSpace(errorMessage)
            ? ""
            : $"<div style=\"background:#fef2f2;border:1px solid #fecaca;color:#b91c1c;border-radius:10px;padding:10px 12px;font-size:13px;margin-bottom:14px;text-align:left\">{WebUtility.HtmlEncode(errorMessage)}</div>";
        var licenseField = needsLicenseInput
            ? "<label style=\"display:block;text-align:left;font-size:12px;font-weight:600;color:#334155;margin-bottom:4px\">License key</label>" +
              "<input name=\"licenseKey\" type=\"text\" required placeholder=\"LANCE-XXXX-XXXX\" style=\"width:100%;box-sizing:border-box;padding:10px 12px;border:1px solid #cbd5e1;border-radius:10px;font-size:14px;margin-bottom:12px;text-transform:uppercase\"/>"
            : "";

        return
$@"<!doctype html><html><head><meta charset=""utf-8""><meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>The Lance Endpoint — Sign in</title></head>
<body style=""margin:0;font-family:Segoe UI,Arial,sans-serif;background:#f3f4f6;color:#06254b"">
<div style=""max-width:440px;margin:7vh auto;background:#fff;border:1px solid #e5e7eb;border-radius:20px;padding:36px 34px;text-align:center;box-shadow:0 10px 40px rgba(6,37,75,.08)"">
  {img}
  <div style=""display:inline-block;background:#fef2f2;color:#b91c1c;font-size:11px;font-weight:700;letter-spacing:.04em;text-transform:uppercase;padding:4px 10px;border-radius:999px;margin-bottom:10px"">Internet blocked</div>
  <h1 style=""font-size:22px;margin:4px 0 6px"">Sign in to The Lance Endpoint</h1>
  <p style=""font-size:14px;color:#475569;margin:0 0 20px"">Startup authentication is required. Sign in below to unblock internet access.</p>
  {errorBanner}
  <form method=""POST"" action=""/__login"" style=""margin:0"">
    {licenseField}
    <label style=""display:block;text-align:left;font-size:12px;font-weight:600;color:#334155;margin-bottom:4px"">Employee code or email address</label>
    <input name=""identifier"" type=""text"" value=""{encodedId}"" required autofocus autocomplete=""username"" style=""width:100%;box-sizing:border-box;padding:10px 12px;border:1px solid #cbd5e1;border-radius:10px;font-size:14px;margin-bottom:12px""/>
    <label style=""display:block;text-align:left;font-size:12px;font-weight:600;color:#334155;margin-bottom:4px"">Password</label>
    <input name=""password"" type=""password"" required autocomplete=""current-password"" style=""width:100%;box-sizing:border-box;padding:10px 12px;border:1px solid #cbd5e1;border-radius:10px;font-size:14px;margin-bottom:18px""/>
    <button type=""submit"" style=""width:100%;background:#06254b;color:#fff;border:none;font-size:14px;font-weight:600;padding:12px 20px;border-radius:12px;cursor:pointer"">Sign in &amp; Restore Internet</button>
  </form>
  <p style=""font-size:12px;color:#64748b;margin:16px 0 0"">
    Prefer the desktop prompt? <a href=""/__signin"" style=""color:#06254b;font-weight:600;text-decoration:underline"">Open sign-in window</a>
  </p>
</div></body></html>";
    }

    private static string BuildSuccessPage()
    {
        var logo = BrandingAssets.LogoWhiteDataUri();
        var img = string.IsNullOrEmpty(logo)
            ? ""
            : $"<img src=\"{logo}\" alt=\"The Lance\" style=\"width:96px;height:96px;margin-bottom:6px\"/>";
        return
$@"<!doctype html><html><head><meta charset=""utf-8""><meta name=""viewport"" content=""width=device-width,initial-scale=1"">
<title>The Lance Endpoint — Signed in</title></head>
<body style=""margin:0;font-family:Segoe UI,Arial,sans-serif;background:#f3f4f6;color:#06254b"">
<div style=""max-width:440px;margin:10vh auto;background:#fff;border:1px solid #e5e7eb;border-radius:20px;padding:36px 34px;text-align:center;box-shadow:0 10px 40px rgba(6,37,75,.08)"">
  {img}
  <div style=""display:inline-block;background:#ecfdf5;color:#047857;font-size:11px;font-weight:700;letter-spacing:.04em;text-transform:uppercase;padding:4px 10px;border-radius:999px;margin-bottom:10px"">Authenticated</div>
  <h1 style=""font-size:22px;margin:4px 0 8px"">Sign-in successful</h1>
  <p style=""font-size:14px;color:#475569;margin:0"">Internet access is being restored. You can continue browsing in a few seconds.</p>
</div></body></html>";
    }

    private static string BuildInfoPage(string heading, string message, bool showBackLink)
    {
        var back = showBackLink
            ? "<p style=\"margin-top:16px\"><a href=\"/\" style=\"color:#06254b;font-size:13px;font-weight:600\">Back to login page</a></p>"
            : "";
        return
$@"<!doctype html><html><head><meta charset=""utf-8""><title>The Lance Endpoint</title></head>
<body style=""font-family:Segoe UI,Arial,sans-serif;text-align:center;margin-top:80px;color:#06254b"">
<h2>{WebUtility.HtmlEncode(heading)}</h2><p style=""color:#475569"">{WebUtility.HtmlEncode(message)}</p>{back}</body></html>";
    }

    private sealed record ParsedHttpRequest(string Method, string Target, string Body);
}
