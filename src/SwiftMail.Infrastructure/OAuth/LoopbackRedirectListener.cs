using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SwiftMail.Infrastructure.OAuth;

/// <summary>
/// Minimal one-shot HTTP listener bound to the loopback interface (RFC 8252 §7.3) that receives the authorization
/// response. Uses a raw socket so no URL ACL / administrator rights are required on Windows.
/// </summary>
public sealed class LoopbackRedirectListener : IDisposable
{
    private readonly TcpListener _listener;

    public LoopbackRedirectListener()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public int Port { get; }

    /// <summary>Waits for the browser redirect and returns the query parameters.</summary>
    public async Task<IReadOnlyDictionary<string, string>> WaitForCallbackAsync(CancellationToken ct)
    {
        while (true)
        {
            using var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            client.ReceiveTimeout = 10_000;
            await using var stream = client.GetStream();
            var requestLine = await ReadRequestLineAsync(stream, ct).ConfigureAwait(false);
            // "GET /?code=...&state=... HTTP/1.1"
            var parts = requestLine?.Split(' ');
            if (parts is null || parts.Length < 2 || parts[0] != "GET")
            {
                await WriteResponseAsync(stream, 400, "Requisição inválida.", ct).ConfigureAwait(false);
                continue;
            }
            var target = parts[1];
            var q = target.IndexOf('?');
            if (q < 0)
            {
                // Favicon or other probe: ignore and keep waiting.
                await WriteResponseAsync(stream, 404, "Não encontrado.", ct).ConfigureAwait(false);
                continue;
            }
            var query = ParseQuery(target[(q + 1)..]);
            var ok = query.ContainsKey("code");
            await WriteResponseAsync(stream, 200, ok
                ? "Autorização concluída. Você já pode fechar esta janela e voltar ao SwiftMail."
                : "A autorização não foi concluída. Volte ao SwiftMail para tentar novamente.", ct).ConfigureAwait(false);
            return query;
        }
    }

    private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            var text = Encoding.ASCII.GetString(buffer, 0, total);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal) || text.Contains("\n\n", StringComparison.Ordinal))
                return text.Split('\n')[0].TrimEnd('\r');
        }
        return total > 0 ? Encoding.ASCII.GetString(buffer, 0, total).Split('\n')[0].TrimEnd('\r') : null;
    }

    public static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            var value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            result[key] = value;
        }
        return result;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status, string message, CancellationToken ct)
    {
        var html = $"<!DOCTYPE html><html lang=\"pt-BR\"><head><meta charset=\"utf-8\"><title>SwiftMail</title></head><body style=\"font-family:Segoe UI,sans-serif;padding:2em\"><h1>SwiftMail</h1><p role=\"status\">{WebUtility.HtmlEncode(message)}</p></body></html>";
        var body = Encoding.UTF8.GetBytes(html);
        var reason = status switch { 200 => "OK", 404 => "Not Found", _ => "Bad Request" };
        var header = $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose() => _listener.Stop();
}
