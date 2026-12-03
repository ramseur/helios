// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Helios.Host.Acme;

/// <summary>
/// A small ACME client (RFC 8555) of Helios's own, for what the library behind <see cref="CertesAcmeClient"/> cannot do: certificates for a
/// <b>public IP address</b>. Let's Encrypt issues those only with its short-lived profile (about six days), so they renew every few days.
/// It uses only .NET's own cryptography: an ES256 account key (kept, protected, in the data folder), the HTTP-01 check answered on Helios's
/// challenge port, and a new P-256 key for each certificate that never leaves this host. Every request is signed; nonces are taken from
/// every answer and a rejected nonce is retried.
/// </summary>
public sealed class HeliosAcmeClient : IAcmeClient
{
    public static readonly Uri LetsEncrypt = new("https://acme-v02.api.letsencrypt.org/directory");
    public static readonly Uri LetsEncryptStaging = new("https://acme-staging-v02.api.letsencrypt.org/directory");
    public const string ShortLivedProfile = "shortlived";
    private const string KeyKind = "-own"; // its own account key file, so the two clients never read each other's key format

    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(75);
    private readonly AcmeSettingsStore _store;
    private readonly HttpClient _http;
    private readonly Uri? _directoryOverride;

    /// <param name="directoryOverride">Another ACME server instead of Let's Encrypt (tests use Pebble); null for Let's Encrypt.</param>
    public HeliosAcmeClient(AcmeSettingsStore store, HttpMessageHandler? handler = null, Uri? directoryOverride = null)
    {
        _store = store;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Helios-ACME/1.0");
        _directoryOverride = directoryOverride;
    }

    public async Task<AcmeCertificate> ObtainAsync(AcmeRequest request, AcmeChallenges challenges, CancellationToken ct)
    {
        try
        {
            var session = await Session.OpenAsync(this, request.UseStaging, ct);
            await session.AccountAsync(request.Email, ct);

            var names = request.Names;
            var order = await session.NewOrderAsync(names, ct);
            var orderUrl = order.Location ?? throw new AcmeException("The certificate authority did not say where the order is.");

            foreach (var authorization in order.Body["authorizations"]!.AsArray().Select(a => new Uri(a!.GetValue<string>())))
                await session.AuthorizeAsync(authorization, challenges, request, ct);

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var finalize = new Uri(order.Body["finalize"]!.GetValue<string>());
            await session.PostAsync(finalize, new JsonObject { ["csr"] = Base64Url(SigningRequest(names, key)) }, ct);

            var done = await session.PollAsync(orderUrl, "valid", ["invalid"], ct);
            var certificateUrl = new Uri(done["certificate"]!.GetValue<string>());
            var chain = await session.PostAsGetTextAsync(certificateUrl, ct);
            return new AcmeCertificate(chain, key.ExportPkcs8PrivateKeyPem());
        }
        catch (AcmeProblem problem)
        {
            throw new AcmeException(Explain(problem.Type, problem.Detail, request), problem);
        }
        catch (HttpRequestException e)
        {
            throw new AcmeException("Could not reach the certificate authority: " + e.Message, e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new AcmeException("The certificate authority did not answer in time.", e);
        }
        finally
        {
            challenges.Clear();
        }
    }

    /// <summary>A certificate signing request for exactly these names: IP addresses as IP entries, anything else as DNS names; no common name for an IP.</summary>
    public static byte[] SigningRequest(IReadOnlyList<string> names, ECDsa key)
    {
        var first = names[0];
        var subject = IPAddress.TryParse(first, out _) ? new X500DistinguishedName("") : new X500DistinguishedName("CN=" + first);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var name in names)
        {
            if (IPAddress.TryParse(name, out var ip)) san.AddIpAddress(ip);
            else san.AddDnsName(name);
        }
        request.CertificateExtensions.Add(san.Build());
        return request.CreateSigningRequest();
    }

    /// <summary>The account key's JWK thumbprint (RFC 7638), which the HTTP-01 answer is built from.</summary>
    public static string Thumbprint(ECDsa key)
    {
        var p = key.ExportParameters(false);
        var canonical = $"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{Base64Url(p.Q.X!)}\",\"y\":\"{Base64Url(p.Q.Y!)}\"}}"; // members in lexical order, no spaces
        return Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    public static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The authority's reason, then what usually causes it, in words an admin can act on.</summary>
    private static string Explain(string type, string? detail, AcmeRequest request)
    {
        var said = string.IsNullOrWhiteSpace(detail) ? "" : "The certificate authority said: " + detail.Trim() + " ";
        var lower = (type + " " + detail).ToLowerInvariant(); // the problem's type (for example rejectedIdentifier) says as much as its wording
        var what = string.Join(" and ", request.Names);
        string hint;
        if (lower.Contains("ratelimit") || lower.Contains("too many"))
            hint = "It is limiting requests for this address. Wait before trying again, and use the test servers while setting up.";
        else if (lower.Contains("rejectedidentifier") || lower.Contains("forbidden") || lower.Contains("reserved") || lower.Contains("private"))
            hint = $"Let's Encrypt issues certificates only for public addresses and public domain names. Check that {what} is this network's public address.";
        else
            hint = $"Check that {what} is this network's public address, that port 80 on your router is forwarded to this PC's challenge port, and that the firewall allows it.";
        return said + hint;
    }

    /// <summary>An error answer from the authority (an RFC 7807 problem document).</summary>
    private sealed class AcmeProblem(string type, string? detail) : Exception(detail ?? type)
    {
        public string Type { get; } = type;
        public string? Detail { get; } = detail;
    }

    private sealed record Reply(HttpStatusCode Status, JsonObject Body, Uri? Location);

    /// <summary>One conversation with the authority: its directory, the account key and id, and the current nonce.</summary>
    private sealed class Session : IDisposable
    {
        private readonly HeliosAcmeClient _client;
        private readonly bool _staging;
        private readonly ECDsa _key;
        private JsonObject _directory = new();
        private string? _nonce;
        private string? _kid;

        private Session(HeliosAcmeClient client, bool staging, ECDsa key) { _client = client; _staging = staging; _key = key; }

        public void Dispose() => _key.Dispose();

        public static async Task<Session> OpenAsync(HeliosAcmeClient client, bool staging, CancellationToken ct)
        {
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var known = client._store.ReadAccountKey(staging, KeyKind);
            if (known is not null) key.ImportFromPem(known);
            else client._store.SaveAccountKey(staging, key.ExportPkcs8PrivateKeyPem(), KeyKind);

            var session = new Session(client, staging, key);
            var url = client._directoryOverride ?? (staging ? LetsEncryptStaging : LetsEncrypt);
            using var response = await client._http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode) throw new AcmeException($"The certificate authority's directory answered {(int)response.StatusCode}.");
            session._directory = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject ?? throw new AcmeException("The certificate authority's directory could not be read.");
            return session;
        }

        private Uri Endpoint(string name) =>
            _directory[name]?.GetValue<string>() is { } u ? new Uri(u) : throw new AcmeException($"The certificate authority does not offer \"{name}\".");

        public async Task AccountAsync(string email, CancellationToken ct)
        {
            var body = new JsonObject { ["termsOfServiceAgreed"] = true };
            if (!string.IsNullOrWhiteSpace(email)) body["contact"] = new JsonArray("mailto:" + email.Trim());
            var reply = await SendAsync(Endpoint("newAccount"), body, useJwk: true, ct);
            _kid = reply.Location?.ToString() ?? throw new AcmeException("The certificate authority did not give an account address.");
        }

        public async Task<Reply> NewOrderAsync(IReadOnlyList<string> names, CancellationToken ct)
        {
            var identifiers = new JsonArray();
            foreach (var name in names) identifiers.Add(new JsonObject { ["type"] = IPAddress.TryParse(name, out _) ? "ip" : "dns", ["value"] = name });
            var body = new JsonObject { ["identifiers"] = identifiers };

            // An IP address certificate needs the short-lived profile; ask for it whenever the authority offers it and an IP is in the order.
            var offered = _directory["meta"]?["profiles"] as JsonObject;
            var wantsShortLived = names.Any(n => IPAddress.TryParse(n, out _));
            if (wantsShortLived)
            {
                if (offered is not null && !offered.ContainsKey(ShortLivedProfile))
                    throw new AcmeException("This certificate authority does not offer short-lived certificates, which an IP address certificate needs.");
                if (offered is not null) body["profile"] = ShortLivedProfile;
            }

            return await SendAsync(Endpoint("newOrder"), body, useJwk: false, ct);
        }

        public async Task AuthorizeAsync(Uri authorization, AcmeChallenges challenges, AcmeRequest request, CancellationToken ct)
        {
            var state = await SendAsync(authorization, null, useJwk: false, ct);
            if (state.Body["status"]?.GetValue<string>() == "valid") return; // checked recently already

            var challenge = state.Body["challenges"]?.AsArray().OfType<JsonObject>().FirstOrDefault(c => c["type"]?.GetValue<string>() == "http-01")
                ?? throw new AcmeException("The certificate authority offered no HTTP check for " + (state.Body["identifier"]?["value"]?.GetValue<string>() ?? "this address") + ".");
            var token = challenge["token"]!.GetValue<string>();
            challenges.Publish(token, token + "." + Thumbprint(_key));
            await SendAsync(new Uri(challenge["url"]!.GetValue<string>()), new JsonObject(), useJwk: false, ct);

            var done = await PollAsync(authorization, "valid", ["invalid", "revoked", "expired", "deactivated"], ct, failure: body =>
            {
                var detail = body["challenges"]?.AsArray().OfType<JsonObject>().Select(c => c["error"]?["detail"]?.GetValue<string>()).FirstOrDefault(d => d is not null);
                return new AcmeProblem("urn:ietf:params:acme:error:unauthorized", detail ?? "The check of the address failed.");
            });
            _ = done;
        }

        /// <summary>Asks for a resource until its status is <paramref name="want"/>, failing on any of <paramref name="bad"/> or after a time limit.</summary>
        public async Task<JsonObject> PollAsync(Uri url, string want, string[] bad, CancellationToken ct, Func<JsonObject, Exception>? failure = null)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(CheckTimeout);
            try
            {
                while (true)
                {
                    var reply = await SendAsync(url, null, useJwk: false, limit.Token);
                    var status = reply.Body["status"]?.GetValue<string>();
                    if (status == want) return reply.Body;
                    if (status is not null && bad.Contains(status))
                        throw failure?.Invoke(reply.Body) ?? new AcmeProblem("urn:ietf:params:acme:error:orderNotReady", reply.Body["error"]?["detail"]?.GetValue<string>() ?? $"It ended as {status}.");
                    await Task.Delay(TimeSpan.FromSeconds(1), limit.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new AcmeException("The certificate authority did not finish in time.");
            }
        }

        public Task<Reply> PostAsync(Uri url, JsonObject body, CancellationToken ct) => SendAsync(url, body, useJwk: false, ct);

        /// <summary>A signed POST-as-GET whose answer is text (the certificate chain in PEM).</summary>
        public async Task<string> PostAsGetTextAsync(Uri url, CancellationToken ct)
        {
            using var response = await SignedAsync(url, null, useJwk: false, accept: "application/pem-certificate-chain", ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) throw Problem(text, response.StatusCode);
            return text;
        }

        private async Task<Reply> SendAsync(Uri url, JsonObject? body, bool useJwk, CancellationToken ct)
        {
            using var response = await SignedAsync(url, body, useJwk, accept: null, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) throw Problem(text, response.StatusCode);
            var json = text.Length == 0 ? new JsonObject() : JsonNode.Parse(text) as JsonObject ?? new JsonObject();
            return new Reply(response.StatusCode, json, response.Headers.Location);
        }

        /// <summary>Sends one signed request; a "bad nonce" answer is retried with the fresh nonce it carries, up to five times.</summary>
        private async Task<HttpResponseMessage> SignedAsync(Uri url, JsonObject? body, bool useJwk, string? accept, CancellationToken ct)
        {
            for (var attempt = 1; ; attempt++)
            {
                _nonce ??= await NewNonceAsync(ct);
                var jws = Sign(url, body, useJwk, _nonce);
                _nonce = null;
                using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(jws, Encoding.UTF8) };
                message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/jose+json");
                if (accept is not null) message.Headers.Accept.ParseAdd(accept);
                var response = await _client._http.SendAsync(message, ct);
                if (response.Headers.TryGetValues("Replay-Nonce", out var nonces)) _nonce = nonces.FirstOrDefault();

                if (response.StatusCode == HttpStatusCode.BadRequest && attempt < 5)
                {
                    var text = await response.Content.ReadAsStringAsync(ct);
                    if (text.Contains("urn:ietf:params:acme:error:badNonce", StringComparison.Ordinal)) { response.Dispose(); continue; }
                    response.Dispose();
                    throw Problem(text, HttpStatusCode.BadRequest);
                }
                return response;
            }
        }

        private async Task<string> NewNonceAsync(CancellationToken ct)
        {
            using var message = new HttpRequestMessage(HttpMethod.Head, Endpoint("newNonce"));
            using var response = await _client._http.SendAsync(message, ct);
            return response.Headers.TryGetValues("Replay-Nonce", out var nonces) && nonces.FirstOrDefault() is { } nonce
                ? nonce : throw new AcmeException("The certificate authority gave no nonce.");
        }

        /// <summary>The flattened JWS: protected header (alg, nonce, url, and the key itself the first time or the account id after), payload, ES256 signature.</summary>
        private string Sign(Uri url, JsonObject? body, bool useJwk, string nonce)
        {
            var header = new JsonObject { ["alg"] = "ES256", ["nonce"] = nonce, ["url"] = url.ToString() };
            if (useJwk || _kid is null)
            {
                var p = _key.ExportParameters(false);
                header["jwk"] = new JsonObject { ["crv"] = "P-256", ["kty"] = "EC", ["x"] = Base64Url(p.Q.X!), ["y"] = Base64Url(p.Q.Y!) };
            }
            else header["kid"] = _kid;

            var protectedPart = Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString()));
            var payloadPart = body is null ? "" : Base64Url(Encoding.UTF8.GetBytes(body.ToJsonString())); // empty payload: POST-as-GET
            var signature = _key.SignData(Encoding.ASCII.GetBytes(protectedPart + "." + payloadPart), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            return new JsonObject { ["protected"] = protectedPart, ["payload"] = payloadPart, ["signature"] = Base64Url(signature) }.ToJsonString();
        }

        private static AcmeProblem Problem(string text, HttpStatusCode status)
        {
            try
            {
                if (JsonNode.Parse(text) is JsonObject p) return new AcmeProblem(p["type"]?.GetValue<string>() ?? "", p["detail"]?.GetValue<string>());
            }
            catch (JsonException) { }
            return new AcmeProblem("", $"It answered {(int)status}.");
        }
    }
}

/// <summary>Sends each request to the client that can do it: a public IP address to Helios's own client, a domain to the existing one.</summary>
public sealed class AcmeClientChooser(CertesAcmeClient domains, HeliosAcmeClient addresses) : IAcmeClient
{
    public Task<AcmeCertificate> ObtainAsync(AcmeRequest request, AcmeChallenges challenges, CancellationToken ct) =>
        request.Names.Any(n => IPAddress.TryParse(n, out _)) ? addresses.ObtainAsync(request, challenges, ct) : domains.ObtainAsync(request, challenges, ct);
}
