using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Unison.Server.VirtualMachines;

/// <summary>
/// Proxmox VE's REST API, signed in with an API token. Every call answers what Proxmox put in <c>data</c>; a refusal
/// becomes an <see cref="IOException"/> with Proxmox's own words. Long work (cloning, starting, snapshots) answers a
/// task, waited for with <see cref="WaitAsync"/>.
/// </summary>
internal sealed class ProxmoxApi : IDisposable
{
    private readonly HttpClient _http;
    private readonly Func<HttpClient> _client;

    /// <param name="address">The API's address, such as <c>https://pve.example:8006</c>.</param>
    /// <param name="token">The API token, <c>user@realm!name</c>.</param>
    /// <param name="secret">The token's secret.</param>
    /// <param name="fingerprint">The SHA-256 fingerprint of the API's certificate, trusted instead of an authority; null to ask an authority.</param>
    public ProxmoxApi(string address, string token, string secret, string? fingerprint)
    {
        byte[]? expected = string.IsNullOrWhiteSpace(fingerprint)
            ? null
            : Convert.FromHexString(fingerprint.Replace(":", "", StringComparison.Ordinal).Trim());
        _client = () =>
        {
            HttpClientHandler handler = new();
            if (expected is not null)
                handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(certificate.RawData), expected);
            HttpClient client = new(handler)
            {
                BaseAddress = new Uri(address.TrimEnd('/') + "/api2/json/"),
                Timeout = Timeout.InfiniteTimeSpan,
            };
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"PVEAPIToken={token}={secret}");
            return client;
        };
        _http = _client();
    }

    public Task<JsonNode?> GetAsync(string path, CancellationToken cancellation) => SendAsync(HttpMethod.Get, path, null, cancellation);

    public Task<JsonNode?> PostAsync(string path, IEnumerable<KeyValuePair<string, string>>? form, CancellationToken cancellation) =>
        SendAsync(HttpMethod.Post, path, form, cancellation);

    public Task<JsonNode?> PutAsync(string path, IEnumerable<KeyValuePair<string, string>> form, CancellationToken cancellation) =>
        SendAsync(HttpMethod.Put, path, form, cancellation);

    public Task<JsonNode?> DeleteAsync(string path, CancellationToken cancellation) =>
        SendAsync(HttpMethod.Delete, path, null, cancellation);

    private async Task<JsonNode?> SendAsync(
        HttpMethod method,
        string path,
        IEnumerable<KeyValuePair<string, string>>? form,
        CancellationToken cancellation
    )
    {
        using HttpRequestMessage request = new(method, path.TrimStart('/'));
        if (form is not null)
            request.Content = new FormUrlEncodedContent(form);
        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            using HttpResponseMessage response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
            return await ReadAsync(response, $"{method} {path}", limit.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new IOException($"Proxmox at {_http.BaseAddress} did not answer: {Reasons(exception)}", exception);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException($"Proxmox did not answer {method} {path} in 2 minutes.");
        }
    }

    private static async Task<JsonNode?> ReadAsync(HttpResponseMessage response, string what, CancellationToken cancellation)
    {
        string body = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
        JsonNode? answer = null;
        try
        {
            answer = body.Length == 0 ? null : JsonNode.Parse(body);
        }
        catch (System.Text.Json.JsonException)
        {
            // Proxmox put its reason in the status line.
        }
        if (!response.IsSuccessStatusCode)
        {
            string details = answer?["errors"] is JsonObject errors
                ? " " + string.Join("; ", errors.Select(each => $"{each.Key}: {each.Value}"))
                : "";
            throw new IOException($"Proxmox refused {what}: {(int)response.StatusCode} {response.ReasonPhrase}{details}".TrimEnd(), null)
            {
                Data = { ["status"] = (int)response.StatusCode },
            };
        }
        return answer?["data"];
    }

    /// <summary>Waits for a task to end; fails with its log's last lines when it did not end well.</summary>
    /// <param name="node">The node it runs on.</param>
    /// <param name="task">Its identifier (UPID), as the call that started it answered.</param>
    /// <param name="limit">How long it may take.</param>
    /// <param name="cancellation">Stops waiting; the task goes on.</param>
    public async Task WaitAsync(string node, JsonNode? task, TimeSpan limit, CancellationToken cancellation)
    {
        string upid = task?.GetValue<string>() ?? throw new IOException("Proxmox started no task.");
        DateTime until = DateTime.UtcNow + limit;
        string path = $"nodes/{node}/tasks/{Uri.EscapeDataString(upid)}";
        while (true)
        {
            JsonNode? status = await GetAsync(path + "/status", cancellation).ConfigureAwait(false);
            if ((string?)status?["status"] == "stopped")
            {
                string exit = (string?)status?["exitstatus"] ?? "";
                if (exit == "OK" || exit.StartsWith("WARNINGS", StringComparison.Ordinal))
                    return;
                JsonNode? log = await GetAsync(path + "/log?limit=1000", cancellation).ConfigureAwait(false);
                string lines = string.Join(
                    " ",
                    (log as JsonArray ?? []).Select(line => (string?)line?["t"]).Where(line => !string.IsNullOrWhiteSpace(line)).TakeLast(3)
                );
                throw new IOException($"Proxmox's task {(string?)status?["type"]} failed: {exit}. {lines}".TrimEnd());
            }
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"Proxmox's task {(string?)status?["type"]} did not end in {limit.TotalMinutes:0} minutes.");
            await Task.Delay(500, cancellation).ConfigureAwait(false);
        }
    }

    /// <summary>Uploads a file to a storage, as content of a kind (<c>import</c> for disks to import).</summary>
    public async Task UploadAsync(string node, string storage, string content, string file, string name, CancellationToken cancellation)
    {
        await using FileStream stream = File.OpenRead(file);
        // Proxmox reads a form only as browsers and curl send it: the boundary unquoted, each part's Content-Disposition
        // first, names quoted. .NET's own form quotes the boundary and puts Content-Type first, and Proxmox drops it.
        string boundary = "unison-" + Guid.NewGuid().ToString("N");
        using MultipartFormDataContent form = new(boundary);
        form.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=" + boundary);
        StringContent kind = new(content);
        kind.Headers.ContentType = null;
        kind.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "\"content\"" };
        form.Add(kind);
        StreamContent disk = new(stream, 1 << 20);
        disk.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data")
        {
            Name = "\"filename\"",
            FileName = $"\"{name}\"",
        };
        disk.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(disk);
        try
        {
            // Proxmox drops a large upload sent before it answers 100 Continue.
            using HttpRequestMessage request = new(HttpMethod.Post, $"nodes/{node}/storage/{storage}/upload") { Content = form };
            request.Headers.ExpectContinue = true;
            // On a connection of its own: Proxmox closes one that served calls before an upload.
            using HttpClient upload = _client();
            using HttpResponseMessage response = await upload.SendAsync(request, cancellation).ConfigureAwait(false);
            JsonNode? task = await ReadAsync(response, $"the upload of {name}", cancellation).ConfigureAwait(false);
            if (task is not null)
                await WaitAsync(node, task, TimeSpan.FromMinutes(30), cancellation).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new IOException($"Uploading {name} to Proxmox failed: {Reasons(exception)}", exception);
        }
    }

    /// <summary>Every machine of the cluster, templates included: name, vmid, node, status and template (1 for a template).</summary>
    public async Task<JsonArray> MachinesAsync(CancellationToken cancellation) =>
        await GetAsync("cluster/resources?type=vm", cancellation).ConfigureAwait(false) as JsonArray ?? [];

    /// <summary>A free machine number.</summary>
    public async Task<int> NextIdAsync(CancellationToken cancellation) =>
        int.Parse(
            (await GetAsync("cluster/nextid", cancellation).ConfigureAwait(false))?.ToString()
                ?? throw new IOException("Proxmox gave no free id."),
            System.Globalization.CultureInfo.InvariantCulture
        );

    /// <summary>An exception's message with those of the exceptions inside it, which say what the network did.</summary>
    private static string Reasons(Exception exception)
    {
        List<string> reasons = [];
        for (Exception? each = exception; each is not null; each = each.InnerException)
            reasons.Add(each.Message.TrimEnd('.'));
        return string.Join(": ", reasons.Distinct()) + ".";
    }

    public void Dispose() => _http.Dispose();
}
