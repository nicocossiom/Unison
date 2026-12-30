using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Unison.Client;

namespace Unison.Server;

/// <summary>
/// Tells people's devices when runs end, through Apple's push service, Firebase Cloud Messaging or a browser's Web Push
/// service. Every message is encrypted to the device (<see cref="PushCrypto"/>) and padded to one size: the services
/// carry it without reading it, and see only when it goes and to which device.
/// </summary>
internal sealed class PushSender : IDisposable
{
    private readonly string _folder;
    private readonly Func<ServerConfig> _config;
    private readonly Action<string> _log;
    private readonly HttpClient _http;
    private readonly ECDsa _webKey;
    private readonly object _lock = new();
    private (string Token, DateTimeOffset Until)? _appleToken;
    private (string Token, DateTimeOffset Until)? _firebaseToken;

    internal sealed record PushEntry(string User, PushRegistration Registration, DateTimeOffset Registered);

    /// <summary>Starts with the server's folder, where the registrations and the Web Push key are kept.</summary>
    public PushSender(string folder, Func<ServerConfig> config, Action<string> log)
    {
        _folder = folder;
        _config = config;
        _log = log;
        _webKey = LoadWebKey();
        WebKey = PushCrypto.Base64Url(PushCrypto.Uncompressed(_webKey.ExportParameters(false).Q));
        string? proxy = config().PushProxy;
        _http = new HttpClient(
            new SocketsHttpHandler
            {
                Proxy = proxy is { Length: > 0 } ? new WebProxy(proxy) : null,
                UseProxy = true,
                PooledConnectionLifetime = TimeSpan.FromMinutes(30),
            }
        )
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>The server's Web Push application key (VAPID), in base64url.</summary>
    public string WebKey { get; }

    /// <summary>What the server can push through now.</summary>
    public PushSetup Setup
    {
        get
        {
            ServerConfig config = _config();
            return new PushSetup(WebKey, Apple(config) is not null, config.PushFirebase is { Length: > 0 });
        }
    }

    private string RegistrationsFile => Path.Combine(_folder, "push.json");

    /// <summary>Registers a device of a person, in place of what it registered before.</summary>
    public void Register(string user, PushRegistration registration)
    {
        if (registration.Service is not (PushServices.Apple or PushServices.Firebase or PushServices.Web))
            throw new ArgumentException($"Notifications are not pushed through \"{registration.Service}\".");
        if (registration.Runs is not (PushRuns.Mine or PushRuns.All))
            throw new ArgumentException($"A device is told about its person's runs ({PushRuns.Mine}) or all of them ({PushRuns.All}).");
        if (string.IsNullOrWhiteSpace(registration.Device) || string.IsNullOrWhiteSpace(registration.Token))
            throw new ArgumentException("A device registers with its name and its token.");
        if (registration.Service == PushServices.Web && !Uri.TryCreate(registration.Token, UriKind.Absolute, out _))
            throw new ArgumentException("A browser registers with the endpoint it was given.");
        if (registration.Service == PushServices.Web && !new Uri(registration.Token).Scheme.Equals("https", StringComparison.Ordinal))
            throw new ArgumentException("A browser's endpoint is reached over HTTPS.");
        try
        {
            if (PushCrypto.FromBase64Url(registration.Key).Length != 65 || PushCrypto.FromBase64Url(registration.Secret).Length != 16)
                throw new FormatException();
        }
        catch (FormatException)
        {
            throw new ArgumentException("A device registers with its P-256 public key and a 16-byte secret, in base64url.");
        }
        lock (_lock)
        {
            List<PushEntry> entries = Load();
            entries.RemoveAll(entry => Same(entry, user, registration.Device));
            entries.Add(new PushEntry(user, registration, DateTimeOffset.Now));
            Save(entries);
        }
    }

    /// <summary>Stops telling a person's device.</summary>
    public void Unregister(string user, string device)
    {
        lock (_lock)
        {
            List<PushEntry> entries = Load();
            if (entries.RemoveAll(entry => Same(entry, user, device)) > 0)
                Save(entries);
        }
    }

    /// <summary>The devices registered.</summary>
    public IReadOnlyList<PushEntry> Registered()
    {
        lock (_lock)
            return Load();
    }

    /// <summary>Tells the devices of those who follow a run that it ended, in the background.</summary>
    /// <param name="run">The run.</param>
    /// <param name="sees">Whether a person may still see runs: a person removed is told nothing.</param>
    public void RunEnded(ServerRun run, Func<string, bool> sees)
    {
        PushNotice notice = PushNotice.Ended(run);
        List<PushEntry> to;
        lock (_lock)
            to =
            [
                .. Load()
                    .Where(entry =>
                        (entry.Registration.Runs == PushRuns.All || string.Equals(entry.User, run.User, StringComparison.OrdinalIgnoreCase))
                        && sees(entry.User)
                    ),
            ];
        foreach (PushEntry entry in to)
            _ = Task.Run(() => SendAsync(entry, notice));
    }

    /// <summary>Sends a notice to a device; a device its service no longer knows is unregistered.</summary>
    internal async Task SendAsync(PushEntry entry, PushNotice notice)
    {
        PushRegistration device = entry.Registration;
        try
        {
            byte[] message = PushCrypto.Encrypt(notice, device.Key, device.Secret);
            using HttpRequestMessage request = device.Service switch
            {
                PushServices.Apple => await AppleAsync(device, notice, message).ConfigureAwait(false),
                PushServices.Firebase => await FirebaseAsync(device, notice, message).ConfigureAwait(false),
                _ => Web(device, notice, message),
            };
            using HttpResponseMessage response = await _http.SendAsync(request).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return;
            string said = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (Gone(device.Service, response.StatusCode, said))
            {
                Unregister(entry.User, device.Device);
                _log($"Unregistered {entry.User}'s {Describe(device)}: its push service no longer knows it");
            }
            else
                _log($"Could not notify {entry.User}'s {Describe(device)}: {(int)response.StatusCode} {Shorten(said)}");
        }
        catch (Exception exception)
            when (exception
                    is HttpRequestException
                        or TaskCanceledException
                        or CryptographicException
                        or IOException
                        or InvalidOperationException
                        or JsonException
            )
        {
            _log($"Could not notify {entry.User}'s {Describe(device)}: {exception.Message}");
        }
    }

    /// <summary>Whether a push service says it no longer delivers to a device.</summary>
    private static bool Gone(string service, HttpStatusCode status, string said) =>
        service switch
        {
            PushServices.Apple => status == HttpStatusCode.Gone || said.Contains("BadDeviceToken", StringComparison.Ordinal),
            PushServices.Firebase => status == HttpStatusCode.NotFound || said.Contains("UNREGISTERED", StringComparison.Ordinal),
            _ => status is HttpStatusCode.NotFound or HttpStatusCode.Gone,
        };

    // ---- Web Push (RFC 8030, with VAPID of RFC 8292) ----------------------------------------------------------------

    private HttpRequestMessage Web(PushRegistration device, PushNotice notice, byte[] message)
    {
        Uri endpoint = new(device.Token);
        string contact = _config().PushContact is { Length: > 0 } given ? given : "";
        string claims =
            $"{{\"aud\":\"{endpoint.GetLeftPart(UriPartial.Authority)}\",\"exp\":{DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds()}"
            + (contact.Length > 0 ? $",\"sub\":\"{JsonEncodedText.Encode(contact)}\"" : "")
            + "}";
        string token = Jwt("{\"typ\":\"JWT\",\"alg\":\"ES256\"}", claims, data => _webKey.SignData(data, HashAlgorithmName.SHA256));
        HttpRequestMessage request = new(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(message) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentEncoding.Add("aes128gcm");
        request.Headers.TryAddWithoutValidation("Authorization", $"vapid t={token}, k={WebKey}");
        request.Headers.TryAddWithoutValidation("TTL", "86400");
        request.Headers.TryAddWithoutValidation("Urgency", "high");
        request.Headers.TryAddWithoutValidation("Topic", notice.Tag.Length <= 32 ? notice.Tag : notice.Tag[^32..]);
        return request;
    }

    /// <summary>The Web Push key, made the first time and kept in the server's folder.</summary>
    private ECDsa LoadWebKey()
    {
        string file = Path.Combine(_folder, "push-web-key.pem");
        ECDsa key = ECDsa.Create();
        if (File.Exists(file))
            key.ImportFromPem(File.ReadAllText(file));
        else
        {
            key.GenerateKey(ECCurve.NamedCurves.nistP256);
            Directory.CreateDirectory(_folder);
            File.WriteAllText(file, key.ExportECPrivateKeyPem());
        }
        return key;
    }

    // ---- Apple (APNs, token-based) -----------------------------------------------------------------------------------

    private sealed record AppleSetup(string KeyFile, string KeyId, string Team, string Topic, bool Sandbox);

    private static AppleSetup? Apple(ServerConfig config) =>
        config
            is {
                PushAppleKey: { Length: > 0 } key,
                PushAppleKeyId: { Length: > 0 } id,
                PushAppleTeam: { Length: > 0 } team,
                PushAppleTopic: { Length: > 0 } topic
            }
            ? new AppleSetup(key, id, team, topic, config.PushAppleSandbox == true)
            : null;

    private async Task<HttpRequestMessage> AppleAsync(PushRegistration device, PushNotice notice, byte[] message)
    {
        AppleSetup apple = Apple(_config()) ?? throw new InvalidOperationException("The server's Apple key is not set up.");
        string token = await AppleTokenAsync(apple).ConfigureAwait(false);
        string host = apple.Sandbox ? "api.sandbox.push.apple.com" : "api.push.apple.com";
        // What Apple shows if the Studio's extension cannot read the message in time: nothing of the run.
        string body =
            "{\"aps\":{\"alert\":{\"title\":\"Unison Studio\",\"body\":\"A run ended.\"},\"mutable-content\":1,\"sound\":\"default\","
            + $"\"thread-id\":\"runs\"}},\"e\":\"{Convert.ToBase64String(message)}\"}}";
        HttpRequestMessage request = new(HttpMethod.Post, $"https://{host}/3/device/{Uri.EscapeDataString(device.Token)}")
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("authorization", "bearer " + token);
        request.Headers.TryAddWithoutValidation("apns-topic", apple.Topic);
        request.Headers.TryAddWithoutValidation("apns-push-type", "alert");
        request.Headers.TryAddWithoutValidation("apns-priority", "10");
        request.Headers.TryAddWithoutValidation("apns-expiration", DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds().ToString());
        request.Headers.TryAddWithoutValidation("apns-collapse-id", notice.Tag);
        return request;
    }

    /// <summary>The token Apple takes, signed with the team's key; Apple wants a new one at most every hour, and refuses one older.</summary>
    private async Task<string> AppleTokenAsync(AppleSetup apple)
    {
        lock (_lock)
            if (_appleToken is { } kept && kept.Until > DateTimeOffset.UtcNow)
                return kept.Token;
        using ECDsa key = ECDsa.Create();
        key.ImportFromPem(await File.ReadAllTextAsync(apple.KeyFile).ConfigureAwait(false));
        string token = Jwt(
            $"{{\"alg\":\"ES256\",\"kid\":\"{JsonEncodedText.Encode(apple.KeyId)}\"}}",
            $"{{\"iss\":\"{JsonEncodedText.Encode(apple.Team)}\",\"iat\":{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}}}",
            data => key.SignData(data, HashAlgorithmName.SHA256)
        );
        lock (_lock)
            _appleToken = (token, DateTimeOffset.UtcNow.AddMinutes(40));
        return token;
    }

    // ---- Firebase Cloud Messaging (HTTP v1) -------------------------------------------------------------------------

    private async Task<HttpRequestMessage> FirebaseAsync(PushRegistration device, PushNotice notice, byte[] message)
    {
        string file = _config().PushFirebase is { Length: > 0 } given
            ? given
            : throw new InvalidOperationException("The server's Firebase account is not set up.");
        using JsonDocument account = JsonDocument.Parse(await File.ReadAllTextAsync(file).ConfigureAwait(false));
        string project = account.RootElement.GetProperty("project_id").GetString() ?? "";
        string token = await FirebaseTokenAsync(account.RootElement).ConfigureAwait(false);
        // A data message only: one with a notification part is shown by Android as it is when the Studio is not running.
        string body =
            $"{{\"message\":{{\"token\":\"{JsonEncodedText.Encode(device.Token)}\",\"data\":{{\"e\":\"{Convert.ToBase64String(message)}\"}},"
            + $"\"android\":{{\"priority\":\"HIGH\",\"ttl\":\"86400s\",\"collapse_key\":\"{JsonEncodedText.Encode(notice.Tag)}\"}}}}}}";
        HttpRequestMessage request = new(
            HttpMethod.Post,
            $"https://fcm.googleapis.com/v1/projects/{Uri.EscapeDataString(project)}/messages:send"
        )
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    /// <summary>An access token for Firebase, from the service account's key, kept until shortly before it expires.</summary>
    private async Task<string> FirebaseTokenAsync(JsonElement account)
    {
        lock (_lock)
            if (_firebaseToken is { } kept && kept.Until > DateTimeOffset.UtcNow)
                return kept.Token;
        string email = account.GetProperty("client_email").GetString() ?? "";
        string tokenUri = account.TryGetProperty("token_uri", out JsonElement uri)
            ? uri.GetString() ?? ""
            : "https://oauth2.googleapis.com/token";
        using RSA key = RSA.Create();
        key.ImportFromPem(account.GetProperty("private_key").GetString());
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string assertion = Jwt(
            "{\"alg\":\"RS256\",\"typ\":\"JWT\"}",
            $"{{\"iss\":\"{JsonEncodedText.Encode(email)}\",\"scope\":\"https://www.googleapis.com/auth/firebase.messaging\","
                + $"\"aud\":\"{JsonEncodedText.Encode(tokenUri)}\",\"iat\":{now},\"exp\":{now + 3600}}}",
            data => key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        );
        using FormUrlEncodedContent form = new([
            new KeyValuePair<string, string>("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer"),
            new KeyValuePair<string, string>("assertion", assertion),
        ]);
        using HttpResponseMessage response = await _http.PostAsync(tokenUri, form).ConfigureAwait(false);
        string said = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Google refused the Firebase account: {(int)response.StatusCode} {Shorten(said)}");
        using JsonDocument answer = JsonDocument.Parse(said);
        string token = answer.RootElement.GetProperty("access_token").GetString() ?? "";
        int lasts = answer.RootElement.TryGetProperty("expires_in", out JsonElement seconds) ? seconds.GetInt32() : 3600;
        lock (_lock)
            _firebaseToken = (token, DateTimeOffset.UtcNow.AddSeconds(lasts - 120));
        return token;
    }

    // ---- Shared ------------------------------------------------------------------------------------------------------

    /// <summary>A JSON Web Token: the header and claims given, signed (ES256 signatures as r and s, as .NET makes them).</summary>
    private static string Jwt(string header, string claims, Func<byte[], byte[]> sign)
    {
        string signed = PushCrypto.Base64Url(header) + "." + PushCrypto.Base64Url(claims);
        return signed + "." + PushCrypto.Base64Url(sign(Encoding.ASCII.GetBytes(signed)));
    }

    private static bool Same(PushEntry entry, string user, string device) =>
        string.Equals(entry.User, user, StringComparison.OrdinalIgnoreCase) && entry.Registration.Device == device;

    private static string Describe(PushRegistration device) =>
        (device.Name is { Length: > 0 } name ? name : device.Device)
        + device.Service switch
        {
            PushServices.Apple => " (Apple)",
            PushServices.Firebase => " (Android)",
            _ => " (browser)",
        };

    private static string Shorten(string text) => text.Length <= 200 ? text : text[..200] + "…";

    private List<PushEntry> Load()
    {
        try
        {
            return File.Exists(RegistrationsFile)
                ? JsonSerializer.Deserialize(File.ReadAllText(RegistrationsFile), ServerJson.Default.PushEntries) ?? []
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void Save(List<PushEntry> entries)
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(RegistrationsFile, JsonSerializer.Serialize(entries, ServerJson.Default.PushEntries));
    }

    public void Dispose()
    {
        _http.Dispose();
        _webKey.Dispose();
    }
}
