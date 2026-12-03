// SPDX-License-Identifier: BUSL-1.1
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Helios.Tests.Integration;

/// <summary>
/// A strict stand-in for Let's Encrypt (RFC 8555), in memory, so Helios's own ACME client can be tested without the network or outside programs.
/// It refuses anything Let's Encrypt would: a bad or reused nonce, a signature that does not verify, a signed URL that is not the one requested,
/// an unknown account, a challenge answer that does not match the account key, and a certificate request whose names differ from the order.
/// It checks the challenge by asking <see cref="ChallengeAnswer"/>, which tests wire to what Helios's challenge endpoint serves.
/// </summary>
public sealed class AcmeTestServer : HttpMessageHandler
{
    public static readonly Uri Directory = new("https://acme.test/dir");
    private const string Base = "https://acme.test/";

    /// <summary>What Helios serves at /.well-known/acme-challenge/{token}, or null when it serves nothing.</summary>
    public Func<string, string?> ChallengeAnswer { get; set; } = _ => null;
    public bool OfferShortLived { get; set; } = true;
    /// <summary>Answer the next signed request with "bad nonce" this many times (as real servers sometimes do).</summary>
    public int BadNoncesToSend { get; set; }
    /// <summary>Refuse orders for these identifiers with "rejectedIdentifier".</summary>
    public HashSet<string> Rejected { get; } = [];

    public int Accounts => _accounts.Count;
    public int BadNoncesSent { get; private set; }
    public List<string> OrderProfiles { get; } = [];
    public List<string> OrderIdentifiers { get; } = [];
    public X509Certificate2 Root { get; }

    private readonly ECDsa _rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ConcurrentDictionary<string, bool> _nonces = new();
    private readonly ConcurrentDictionary<string, ECDsa> _accounts = new();           // account URL -> its public key
    private readonly ConcurrentDictionary<string, string> _accountByThumbprint = new();
    private readonly ConcurrentDictionary<string, JsonObject> _orders = new();
    private readonly ConcurrentDictionary<string, (string Order, string Type, string Value, string Token, string Status, string? Error)> _authorizations = new();
    private readonly ConcurrentDictionary<string, string> _certificates = new();
    private int _next;

    public AcmeTestServer()
    {
        var request = new CertificateRequest("CN=Helios Test ACME Root", _rootKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        Root = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    private string Id(string kind) => $"{Base}{kind}/{Interlocked.Increment(ref _next)}";

    private string NewNonce() { var n = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)); _nonces[n] = true; return n; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        if (request.Method == HttpMethod.Get && url == Directory.ToString())
        {
            var meta = new JsonObject { ["termsOfService"] = Base + "terms" };
            meta["profiles"] = OfferShortLived ? new JsonObject { ["classic"] = "90 days", ["shortlived"] = "about 6 days" } : new JsonObject { ["classic"] = "90 days" };
            return Json(HttpStatusCode.OK, new JsonObject { ["newNonce"] = Base + "nonce", ["newAccount"] = Base + "account", ["newOrder"] = Base + "order", ["meta"] = meta });
        }
        if (request.Method == HttpMethod.Head && url == Base + "nonce") return WithNonce(new HttpResponseMessage(HttpStatusCode.OK));
        if (request.Method != HttpMethod.Post) return Problem(HttpStatusCode.MethodNotAllowed, "malformed", "Only signed POST requests are accepted.");
        if (request.Content?.Headers.ContentType?.MediaType != "application/jose+json") return Problem(HttpStatusCode.UnsupportedMediaType, "malformed", "Content-Type must be application/jose+json.");

        // ---- the signature, the nonce, the URL and the key, all checked like a real server
        var jws = JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
        var protectedPart = jws["protected"]!.GetValue<string>();
        var payloadPart = jws["payload"]!.GetValue<string>();
        var header = JsonNode.Parse(Encoding.UTF8.GetString(FromBase64Url(protectedPart)))!.AsObject();
        var nonce = header["nonce"]?.GetValue<string>();
        if (header["alg"]?.GetValue<string>() != "ES256") return Problem(HttpStatusCode.BadRequest, "badSignatureAlgorithm", "Only ES256 here.");
        if (header["url"]?.GetValue<string>() != url) return Problem(HttpStatusCode.Unauthorized, "unauthorized", "The signed URL is not the one requested.");
        if (BadNoncesToSend > 0) { BadNoncesToSend--; BadNoncesSent++; if (nonce is not null) _nonces.TryRemove(nonce, out _); return Problem(HttpStatusCode.BadRequest, "badNonce", "Try again with a fresh nonce."); }
        if (nonce is null || !_nonces.TryRemove(nonce, out _)) return Problem(HttpStatusCode.BadRequest, "badNonce", "That nonce is unknown or was already used.");

        ECDsa key;
        string? account = null;
        if (header["jwk"] is JsonObject jwk)
        {
            if (url != Base + "account") return Problem(HttpStatusCode.BadRequest, "malformed", "A JWK is only allowed when creating an account.");
            key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = FromBase64Url(jwk["x"]!.GetValue<string>()), Y = FromBase64Url(jwk["y"]!.GetValue<string>()) } });
        }
        else
        {
            account = header["kid"]?.GetValue<string>();
            if (account is null || !_accounts.TryGetValue(account, out key!)) return Problem(HttpStatusCode.Unauthorized, "accountDoesNotExist", "Unknown account.");
        }
        if (!key.VerifyData(Encoding.ASCII.GetBytes(protectedPart + "." + payloadPart), FromBase64Url(jws["signature"]!.GetValue<string>()), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            return Problem(HttpStatusCode.BadRequest, "malformed", "The signature does not verify.");
        var payload = payloadPart.Length == 0 ? null : JsonNode.Parse(Encoding.UTF8.GetString(FromBase64Url(payloadPart))) as JsonObject;

        // ---- the resources
        if (url == Base + "account")
        {
            if (payload?["termsOfServiceAgreed"]?.GetValue<bool>() != true) return Problem(HttpStatusCode.BadRequest, "userActionRequired", "Agree to the terms.");
            var thumbprint = JwkThumbprint(key);
            var created = !_accountByThumbprint.ContainsKey(thumbprint);
            var location = _accountByThumbprint.GetOrAdd(thumbprint, _ => Id("acct"));
            _accounts.TryAdd(location, key);
            var reply = Json(created ? HttpStatusCode.Created : HttpStatusCode.OK, new JsonObject { ["status"] = "valid" });
            reply.Headers.Location = new Uri(location);
            return reply;
        }

        if (url == Base + "order")
        {
            var identifiers = payload!["identifiers"]!.AsArray().OfType<JsonObject>().ToList();
            var profile = payload["profile"]?.GetValue<string>();
            OrderProfiles.Add(profile ?? "(none)");
            foreach (var i in identifiers) OrderIdentifiers.Add($"{i["type"]}:{i["value"]}");
            if (identifiers.Any(i => i["type"]!.GetValue<string>() == "ip") && profile != "shortlived")
                return Problem(HttpStatusCode.BadRequest, "rejectedIdentifier", "IP address identifiers need the shortlived profile.");
            if (identifiers.FirstOrDefault(i => Rejected.Contains(i["value"]!.GetValue<string>())) is { } rejected)
                return Problem(HttpStatusCode.BadRequest, "rejectedIdentifier", $"Cannot issue for \"{rejected["value"]}\": the address is not public.");

            var orderUrl = Id("order");
            var authorizations = new JsonArray();
            foreach (var i in identifiers)
            {
                var authorization = Id("authz");
                _authorizations[authorization] = (orderUrl, i["type"]!.GetValue<string>(), i["value"]!.GetValue<string>(), Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), "pending", null);
                authorizations.Add(authorization);
            }
            var order = new JsonObject { ["status"] = "pending", ["identifiers"] = new JsonArray(identifiers.Select(i => (JsonNode)i.DeepClone()).ToArray()), ["authorizations"] = authorizations, ["finalize"] = orderUrl + "/finalize", ["profile"] = profile, ["account"] = account };
            _orders[orderUrl] = order;
            var reply = Json(HttpStatusCode.Created, order);
            reply.Headers.Location = new Uri(orderUrl);
            return reply;
        }

        if (_authorizations.TryGetValue(url, out var authz))
        {
            if (payload is not null) return Problem(HttpStatusCode.BadRequest, "malformed", "An authorization is read with POST-as-GET (an empty payload).");
            return Json(HttpStatusCode.OK, AuthorizationJson(url, authz));
        }

        if (url.EndsWith("/challenge", StringComparison.Ordinal) && _authorizations.TryGetValue(url[..^"/challenge".Length], out var pending))
        {
            var authorization = url[..^"/challenge".Length];
            var expected = pending.Token + "." + JwkThumbprint(_accounts[account!]);
            var served = ChallengeAnswer(pending.Token);
            pending = served == expected
                ? pending with { Status = "valid" }
                : pending with { Status = "invalid", Error = served is null ? $"Fetching http://{pending.Value}/.well-known/acme-challenge/{pending.Token}: connection refused" : "The key authorization served does not match." };
            _authorizations[authorization] = pending;
            var order = _orders[pending.Order];
            var mine = _authorizations.Values.Where(a => a.Order == pending.Order).ToList();
            order["status"] = mine.Any(a => a.Status == "invalid") ? "invalid" : mine.All(a => a.Status == "valid") ? "ready" : "pending";
            return Json(HttpStatusCode.OK, new JsonObject { ["type"] = "http-01", ["url"] = url, ["status"] = "processing", ["token"] = pending.Token });
        }

        if (url.EndsWith("/finalize", StringComparison.Ordinal) && _orders.TryGetValue(url[..^"/finalize".Length], out var toFinalize))
        {
            if (toFinalize["status"]!.GetValue<string>() != "ready") return Problem(HttpStatusCode.Forbidden, "orderNotReady", "The order is not ready.");
            var csr = CertificateRequest.LoadSigningRequest(FromBase64Url(payload!["csr"]!.GetValue<string>()), HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
            var san = csr.CertificateExtensions.OfType<X509SubjectAlternativeNameExtension>().Single();
            var asked = san.EnumerateIPAddresses().Select(a => "ip:" + a).Concat(san.EnumerateDnsNames().Select(d => "dns:" + d)).OrderBy(s => s).ToList();
            var ordered = toFinalize["identifiers"]!.AsArray().OfType<JsonObject>().Select(i =>
            {
                var value = i["value"]!.GetValue<string>();
                return $"{i["type"]}:{(IPAddress.TryParse(value, out var ip) ? ip.ToString() : value)}";
            }).OrderBy(s => s).ToList();
            if (!asked.SequenceEqual(ordered)) return Problem(HttpStatusCode.BadRequest, "badCSR", $"The request names {string.Join(", ", asked)}, the order {string.Join(", ", ordered)}.");

            var shortLived = toFinalize["profile"]?.GetValue<string>() == "shortlived";
            var request2 = new CertificateRequest(csr.SubjectName, csr.PublicKey, HashAlgorithmName.SHA256);
            request2.CertificateExtensions.Add(san);
            request2.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            var notBefore = DateTimeOffset.UtcNow.AddMinutes(-1);
            using var leaf = request2.Create(Root.SubjectName, X509SignatureGenerator.CreateForECDsa(_rootKey), notBefore, notBefore + (shortLived ? TimeSpan.FromHours(160) : TimeSpan.FromDays(90)), RandomNumberGenerator.GetBytes(16));
            var orderUrl = url[..^"/finalize".Length];
            _certificates[orderUrl + "/cert"] = leaf.ExportCertificatePem() + "\n" + Root.ExportCertificatePem() + "\n";
            toFinalize["status"] = "valid";
            toFinalize["certificate"] = orderUrl + "/cert";
            return Json(HttpStatusCode.OK, toFinalize);
        }

        if (_orders.TryGetValue(url, out var orderState)) return Json(HttpStatusCode.OK, orderState);

        if (_certificates.TryGetValue(url, out var chain))
        {
            var reply = WithNonce(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(chain, Encoding.ASCII) });
            reply.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pem-certificate-chain");
            return reply;
        }

        return Problem(HttpStatusCode.NotFound, "malformed", "No such resource.");
    }

    private static JsonObject AuthorizationJson(string url, (string Order, string Type, string Value, string Token, string Status, string? Error) a)
    {
        var challenge = new JsonObject { ["type"] = "http-01", ["url"] = url + "/challenge", ["token"] = a.Token, ["status"] = a.Status == "valid" ? "valid" : a.Status == "invalid" ? "invalid" : "pending" };
        if (a.Error is not null) challenge["error"] = new JsonObject { ["type"] = "urn:ietf:params:acme:error:connection", ["detail"] = a.Error };
        return new JsonObject { ["status"] = a.Status, ["identifier"] = new JsonObject { ["type"] = a.Type, ["value"] = a.Value }, ["challenges"] = new JsonArray(challenge) };
    }

    /// <summary>RFC 7638, written separately from Helios's own, so the two check each other.</summary>
    public static string JwkThumbprint(ECDsa key)
    {
        var p = key.ExportParameters(false);
        var json = new JsonObject { ["crv"] = "P-256", ["kty"] = "EC", ["x"] = ToBase64Url(p.Q.X!), ["y"] = ToBase64Url(p.Q.Y!) }.ToJsonString();
        return ToBase64Url(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    private static string ToBase64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
    }

    private HttpResponseMessage WithNonce(HttpResponseMessage response) { response.Headers.Add("Replay-Nonce", NewNonce()); return response; }

    private HttpResponseMessage Json(HttpStatusCode status, JsonObject body) =>
        WithNonce(new HttpResponseMessage(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") });

    private HttpResponseMessage Problem(HttpStatusCode status, string type, string detail) =>
        WithNonce(new HttpResponseMessage(status) { Content = new StringContent(new JsonObject { ["type"] = "urn:ietf:params:acme:error:" + type, ["detail"] = detail }.ToJsonString(), Encoding.UTF8, "application/problem+json") });

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _rootKey.Dispose(); Root.Dispose(); foreach (var k in _accounts.Values) k.Dispose(); }
        base.Dispose(disposing);
    }
}
