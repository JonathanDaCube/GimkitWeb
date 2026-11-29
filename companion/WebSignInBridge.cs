using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace GimkitWebNotifications;

internal static class WebSignInBridge
{
    private const string WebsiteOrigin = "https://jonathandacube.github.io";
    private const string CompanionAuthPath = "/GimkitWeb/companion-auth/";

    internal static async Task<(string RefreshToken, string Email)> SignInAsync(CancellationToken cancellation)
    {
        var (listener, port) = StartListener();
        using (listener)
        {
            string state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            string url = $"{WebsiteOrigin}{CompanionAuthPath}?port={port}#state={state}";

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            using var browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })
                ?? throw new InvalidOperationException("Could not open the Gimkit Community sign-in page.");
            Console.WriteLine("Complete sign-in in your browser. This command will continue when the browser returns to the app.");

            try
            {
                while (true)
                {
                    var context = await listener.GetContextAsync().WaitAsync(timeout.Token);
                    using (context.Response)
                    {
                        if (!string.Equals(context.Request.Headers["Origin"], WebsiteOrigin, StringComparison.Ordinal))
                        {
                            context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                            await RespondAsync(context.Response, "Sign-in request was not from Gimkit Community.");
                            continue;
                        }

                        AddCorsHeaders(context.Response);
                        if (context.Request.HttpMethod == "OPTIONS")
                        {
                            context.Response.StatusCode = (int)HttpStatusCode.NoContent;
                            context.Response.Close();
                            continue;
                        }

                        if (context.Request.HttpMethod != "POST" ||
                            context.Request.Url?.AbsolutePath != "/signin" ||
                            context.Request.ContentLength64 is <= 0 or > 16384 ||
                            context.Request.ContentType?.StartsWith("application/x-www-form-urlencoded",
                                StringComparison.OrdinalIgnoreCase) != true)
                        {
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                            await RespondAsync(context.Response, "Invalid sign-in callback.");
                            continue;
                        }

                        using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
                        string body = await reader.ReadToEndAsync(timeout.Token);
                        Dictionary<string, string> fields;
                        try { fields = ParseForm(body); }
                        catch (FormatException)
                        {
                            context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                            await RespondAsync(context.Response, "Invalid sign-in callback data.");
                            continue;
                        }
                        if (!fields.TryGetValue("state", out string? receivedState) ||
                            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state),
                                Encoding.UTF8.GetBytes(receivedState)) ||
                            !fields.TryGetValue("refreshToken", out string? refreshToken) ||
                            string.IsNullOrWhiteSpace(refreshToken) ||
                            !fields.TryGetValue("email", out string? email) ||
                            string.IsNullOrWhiteSpace(email))
                        {
                            context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                            await RespondAsync(context.Response, "Sign-in callback could not be verified.");
                            continue;
                        }

                        context.Response.StatusCode = (int)HttpStatusCode.OK;
                        await RespondAsync(context.Response, "Sign-in received. Return to the app.");
                        return (refreshToken, email);
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new TimeoutException("Sign-in was not completed within five minutes.");
            }
        }
    }

    private static (HttpListener Listener, int Port) StartListener()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            using var reservation = new TcpListener(IPAddress.Loopback, 0);
            reservation.Start();
            int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                return (listener, port);
            }
            catch (HttpListenerException) when (attempt < 4)
            {
                listener.Close();
            }
        }
        throw new IOException("Could not start the local sign-in callback.");
    }

    private static void AddCorsHeaders(HttpListenerResponse response)
    {
        response.Headers["Access-Control-Allow-Origin"] = WebsiteOrigin;
        response.Headers["Access-Control-Allow-Methods"] = "POST, OPTIONS";
        response.Headers["Access-Control-Allow-Headers"] = "Content-Type";
        response.Headers["Access-Control-Allow-Private-Network"] = "true";
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["Vary"] = "Origin";
    }

    private static async Task RespondAsync(HttpListenerResponse response, string message)
    {
        response.ContentType = "text/plain; charset=utf-8";
        byte[] bytes = Encoding.UTF8.GetBytes(message);
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
        response.Close();
    }

    private static Dictionary<string, string> ParseForm(string body)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string part in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = part.Split('=', 2);
            if (pair.Length != 2) throw new FormatException("Invalid form field.");
            string key = Uri.UnescapeDataString(pair[0].Replace('+', ' '));
            string value = Uri.UnescapeDataString(pair[1].Replace('+', ' '));
            if (!fields.TryAdd(key, value)) throw new FormatException("Duplicate form field.");
        }
        return fields;
    }
}
