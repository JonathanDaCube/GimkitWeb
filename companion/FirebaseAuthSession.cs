using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GimkitWebNotifications;

internal static class FirebaseAuthSession
{
    private const string ApiKey = "AIzaSyDq6eOzOWLd88XG-wFo0LN1O3l2Yyvdfls";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly string StateDirectory = Path.Combine(
        Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GimkitWebNotifications");
    private static readonly string TokenFile = Path.Combine(StateDirectory, "firebase-refresh-token.bin");
    private static readonly string LockFile = Path.Combine(StateDirectory, "firebase-auth.lock");

    internal static async Task SignInAsync(string refreshToken, string expectedEmail, CancellationToken cancellation)
    {
        await using var authLock = await AcquireLockAsync(cancellation);
        var tokens = await RefreshAsync(refreshToken, cancellation);
        if (!tokens.EmailVerified ||
            !string.Equals(tokens.Email, expectedEmail, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The website sign-in did not provide the expected verified account.");
        await SaveRefreshTokenAsync(tokens.RefreshToken);
        Console.WriteLine($"Signed in to Gimkit Community as {tokens.Email}.");
    }

    internal static async Task<string> GetIdTokenAsync(CancellationToken cancellation)
    {
        await using var authLock = await AcquireLockAsync(cancellation);
        if (!File.Exists(TokenFile))
            throw new InvalidOperationException("Sign in first with gimkitapp signin.");

        byte[] protectedToken = await File.ReadAllBytesAsync(TokenFile, cancellation);
        byte[] tokenBytes = Unprotect(protectedToken);
        string refreshToken;
        try { refreshToken = Encoding.UTF8.GetString(tokenBytes); }
        finally { CryptographicOperations.ZeroMemory(tokenBytes); }

        var tokens = await RefreshAsync(refreshToken, cancellation);
        if (!tokens.EmailVerified)
            throw new InvalidOperationException("The saved account is no longer email-verified. Run gimkitapp signin again.");
        await SaveRefreshTokenAsync(tokens.RefreshToken);
        return tokens.IdToken;
    }

    internal static async Task SignOutAsync(CancellationToken cancellation)
    {
        await using var authLock = await AcquireLockAsync(cancellation);
        if (File.Exists(TokenFile)) File.Delete(TokenFile);
        Console.WriteLine("Signed out of Gimkit Community.");
    }

    private static async Task<FileStream> AcquireLockAsync(CancellationToken cancellation)
    {
        Directory.CreateDirectory(StateDirectory);
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            try { return new FileStream(LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            {
                await Task.Delay(100, cancellation);
            }
        }
    }

    private static async Task SaveRefreshTokenAsync(string refreshToken)
    {
        byte[] tokenBytes = Encoding.UTF8.GetBytes(refreshToken);
        byte[] protectedToken;
        try { protectedToken = Protect(tokenBytes); }
        finally { CryptographicOperations.ZeroMemory(tokenBytes); }
        Directory.CreateDirectory(StateDirectory);
        string temporary = TokenFile + ".tmp";
        await File.WriteAllBytesAsync(temporary, protectedToken);
        File.Move(temporary, TokenFile, overwrite: true);
        CryptographicOperations.ZeroMemory(protectedToken);
    }

    private static async Task<TokenResult> RefreshAsync(string refreshToken, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://securetoken.googleapis.com/v1/token?key={ApiKey}")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken
            })
        };
        using var response = await Client.SendAsync(request, cancellation);
        string content = await response.Content.ReadAsStringAsync(cancellation);
        if (!response.IsSuccessStatusCode)
        {
            string detail = "Firebase rejected the sign-in session.";
            try
            {
                using var error = JsonDocument.Parse(content);
                detail = error.RootElement.GetProperty("error").GetProperty("message").GetString() ?? detail;
            }
            catch (JsonException) { }
            throw new InvalidOperationException($"Could not refresh the Gimkit Community sign-in ({detail}). Run gimkitapp signin again.");
        }

        var tokens = JsonSerializer.Deserialize<RefreshResponse>(content)
            ?? throw new InvalidDataException("Firebase returned an invalid sign-in response.");
        var claims = ReadClaims(tokens.IdToken);
        return new TokenResult(tokens.IdToken, tokens.RefreshToken, claims.Email, claims.EmailVerified);
    }

    private static (string Email, bool EmailVerified) ReadClaims(string idToken)
    {
        string[] parts = idToken.Split('.');
        if (parts.Length != 3) throw new InvalidDataException("Firebase returned an invalid ID token.");
        string payload = parts[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        using var claims = JsonDocument.Parse(Convert.FromBase64String(payload));
        string email = claims.RootElement.TryGetProperty("email", out var emailValue)
            ? emailValue.GetString() ?? string.Empty
            : string.Empty;
        bool emailVerified = claims.RootElement.TryGetProperty("email_verified", out var verifiedValue) &&
            verifiedValue.ValueKind == JsonValueKind.True;
        return (email, emailVerified);
    }

    private static byte[] Protect(byte[] plaintext)
    {
        var input = ToBlob(plaintext);
        try
        {
            if (!CryptProtectData(ref input, "Gimkit Community sign-in", IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, 1, out var output))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try { return FromBlob(output); }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(input.Data); }
    }

    private static byte[] Unprotect(byte[] ciphertext)
    {
        var input = ToBlob(ciphertext);
        try
        {
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, 1, out var output))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try { return FromBlob(output); }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(input.Data); }
    }

    private static DataBlob ToBlob(byte[] bytes)
    {
        IntPtr data = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, data, bytes.Length);
        return new DataBlob { Length = bytes.Length, Data = data };
    }

    private static byte[] FromBlob(DataBlob blob)
    {
        byte[] bytes = new byte[blob.Length];
        Marshal.Copy(blob.Data, bytes, 0, blob.Length);
        return bytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(ref DataBlob input, string description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr optionalEntropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private sealed record RefreshResponse(
        [property: JsonPropertyName("id_token")] string IdToken,
        [property: JsonPropertyName("refresh_token")] string RefreshToken);

    private sealed record TokenResult(string IdToken, string RefreshToken, string Email, bool EmailVerified);
}
