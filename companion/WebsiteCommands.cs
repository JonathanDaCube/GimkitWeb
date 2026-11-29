using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace GimkitWebNotifications;

internal static class WebsiteCommands
{
    private const string Database = "https://gimkit-web-default-rtdb.asia-southeast1.firebasedatabase.app";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15) };

    internal static async Task<int> RunMeetingAsync(string[] args, CancellationToken cancellation)
    {
        if (args.Length == 2 && args[0].Equals("new", StringComparison.OrdinalIgnoreCase))
        {
            string link = args[1].Trim();
            if (!TryGetWebLink(link, out _))
                throw new ArgumentException("Meeting links must be valid HTTP or HTTPS URLs.");
            var payload = new Dictionary<string, object>
            {
                ["title"] = link,
                ["link"] = link,
                ["createdAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            await PostAsync("activeMeetings", payload, cancellation);
            Console.WriteLine("Meeting posted to Gimkit Community.");
            return 0;
        }

        if (args.Length >= 1 && args[0].Equals("latest", StringComparison.OrdinalIgnoreCase) &&
            (args.Length == 1 || args.Length == 2 &&
             (args[1].Equals("link", StringComparison.OrdinalIgnoreCase) ||
              args[1].Equals("join", StringComparison.OrdinalIgnoreCase))))
        {
            var meeting = await GetLatestMeetingAsync(cancellation);
            if (meeting is null)
            {
                Console.Error.WriteLine("There are no active meetings.");
                return 1;
            }
            if (args.Length == 1)
            {
                Console.WriteLine(meeting.Title);
                if (!string.IsNullOrEmpty(meeting.Link)) Console.WriteLine(meeting.Link);
                return 0;
            }
            if (args[1].Equals("link", StringComparison.OrdinalIgnoreCase))
            {
                if (meeting.Link is null)
                {
                    Console.Error.WriteLine("The latest active meeting does not have a join link.");
                    return 1;
                }
                Console.WriteLine(meeting.Link);
                return 0;
            }
            if (meeting.Link is null || !TryGetWebLink(meeting.Link, out _))
            {
                Console.Error.WriteLine("The latest active meeting does not have a valid HTTP or HTTPS join link.");
                return 1;
            }
            using var browser = Process.Start(new ProcessStartInfo(meeting.Link) { UseShellExecute = true })
                ?? throw new InvalidOperationException("Could not open the latest meeting link.");
            Console.WriteLine("Opened the latest meeting link.");
            return 0;
        }

        PrintUsage("meeting");
        return 2;
    }

    internal static async Task<int> RunGameAsync(string[] args, CancellationToken cancellation)
    {
        if (args.Length != 3 || !args[0].Equals("new", StringComparison.OrdinalIgnoreCase))
        {
            PrintUsage("game");
            return 2;
        }

        string code = NormalizeGameCode(args[1]);
        string mode = args[2].Trim();
        if (code.Length is < 1 or > 80 || code.Any(char.IsControl))
            throw new ArgumentException("Game codes must be 1 to 80 characters.");
        if (mode.Length is < 1 or > 80 || mode.Any(char.IsControl))
            throw new ArgumentException("Game modes must be 1 to 80 characters.");

        using (var response = await Client.GetAsync($"{Database}/activeGames.json", cancellation))
        {
            await EnsureSuccessAsync(response, cancellation);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellation));
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.EnumerateObject().Any(item =>
                    item.Value.ValueKind == JsonValueKind.Object &&
                    item.Value.TryGetProperty("code", out var existingCode) &&
                        existingCode.ValueKind == JsonValueKind.String &&
                    string.Equals(existingCode.GetString(), code, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Game code {code} is already active.");
        }

        var payload = new Dictionary<string, object>
        {
            ["code"] = code,
            ["mode"] = mode,
            ["createdAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        await PostAsync("activeGames", payload, cancellation);
        Console.WriteLine($"Game {code} ({mode}) posted to Gimkit Community.");
        return 0;
    }

    internal static string NormalizeGameCode(string code) =>
        string.Concat(code.Trim().ToUpperInvariant().Where(character => !char.IsWhiteSpace(character)));

    internal static bool TryGetWebLink(string value, out Uri? uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    internal static async Task<ActiveMeeting?> GetLatestMeetingAsync(CancellationToken cancellation)
    {
        using var response = await Client.GetAsync($"{Database}/activeMeetings.json", cancellation);
        await EnsureSuccessAsync(response, cancellation);
        return ParseLatestMeeting(await response.Content.ReadAsStringAsync(cancellation));
    }

    internal static ActiveMeeting? ParseLatestMeeting(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
        ActiveMeeting? latest = null;
        foreach (var item in document.RootElement.EnumerateObject())
        {
            if (item.Value.ValueKind != JsonValueKind.Object) continue;
            string title = item.Value.TryGetProperty("title", out var titleValue) &&
                titleValue.ValueKind == JsonValueKind.String
                ? titleValue.GetString() ?? string.Empty
                : string.Empty;
            if (string.IsNullOrWhiteSpace(title)) continue;
            long createdAt = item.Value.TryGetProperty("createdAt", out var createdValue) &&
                createdValue.TryGetInt64(out long value) ? value : 0;
            string? link = item.Value.TryGetProperty("link", out var linkValue) &&
                linkValue.ValueKind == JsonValueKind.String
                ? linkValue.GetString()
                : null;
            if (link is null && TryGetWebLink(title, out _)) link = title;
            if (latest is null || createdAt > latest.CreatedAt)
                latest = new ActiveMeeting(title, link, createdAt);
        }
        return latest;
    }

    private static async Task PostAsync(string path, Dictionary<string, object> payload, CancellationToken cancellation)
    {
        string token = await FirebaseAuthSession.GetIdTokenAsync(cancellation);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{Database}/{path}.json?auth={Uri.EscapeDataString(token)}")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        using var response = await Client.SendAsync(request, cancellation);
        await EnsureSuccessAsync(response, cancellation);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        if (response.IsSuccessStatusCode) return;
        string detail = await response.Content.ReadAsStringAsync(cancellation);
        if (detail.Length > 500) detail = detail[..500];
        if ((int)response.StatusCode is 401 or 403)
            throw new InvalidOperationException($"Firebase denied the request. Confirm you are signed in with a verified account and have website write access. {detail}");
        throw new HttpRequestException($"Gimkit Community request failed with HTTP {(int)response.StatusCode}: {detail}");
    }

    private static void PrintUsage(string command)
    {
        if (command == "meeting")
            Console.Error.WriteLine("Usage: gimkitapp meeting new <link> | meeting latest [link|join]");
        else
            Console.Error.WriteLine("Usage: gimkitapp game new <code> <mode>");
    }

    internal sealed record ActiveMeeting(string Title, string? Link, long CreatedAt);
}
