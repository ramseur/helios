// SPDX-License-Identifier: BUSL-1.1
using Certes;
using Certes.Acme;
using Certes.Acme.Resource;

namespace Helios.Host.Acme;

/// <summary>
/// Gets a certificate from Let's Encrypt with the HTTP-01 check: Let's Encrypt fetches a small answer from
/// <c>http://domain/.well-known/acme-challenge/token</c> (port 80, which the admin forwards to Helios's challenge port), and then issues the certificate.
/// The account key is kept between runs; the certificate's own key is made new each time and never leaves this host.
/// </summary>
public sealed class CertesAcmeClient(AcmeSettingsStore store) : IAcmeClient
{
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(75);

    public async Task<AcmeCertificate> ObtainAsync(AcmeRequest request, AcmeChallenges challenges, CancellationToken ct)
    {
        try
        {
            var server = request.UseStaging ? WellKnownServers.LetsEncryptStagingV2 : WellKnownServers.LetsEncryptV2;
            var known = store.ReadAccountKey(request.UseStaging);
            var acme = new AcmeContext(server, known is null ? KeyFactory.NewKey(KeyAlgorithm.ES256) : KeyFactory.FromPem(known));
            if (known is null)
            {
                var contact = string.IsNullOrWhiteSpace(request.Email) ? Array.Empty<string>() : new[] { "mailto:" + request.Email.Trim() };
                await acme.NewAccount(contact, termsOfServiceAgreed: true);
                store.SaveAccountKey(request.UseStaging, acme.AccountKey.ToPem());
            }

            var order = await acme.NewOrder([request.Domain]);
            var authorization = (await order.Authorizations()).First();
            var challenge = await authorization.Http();
            challenges.Publish(challenge.Token, challenge.KeyAuthz);
            await challenge.Validate();

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(CheckTimeout);
            try
            {
                while (true)
                {
                    var state = await authorization.Resource();
                    if (state.Status == AuthorizationStatus.Valid) break;
                    if (state.Status is AuthorizationStatus.Invalid or AuthorizationStatus.Revoked or AuthorizationStatus.Expired or AuthorizationStatus.Deactivated)
                        throw new AcmeException(Explain((await challenge.Resource()).Error?.Detail, request));
                    await Task.Delay(TimeSpan.FromSeconds(2), limit.Token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new AcmeException("Let's Encrypt did not finish checking the domain in time. " + Explain(null, request));
            }

            var key = KeyFactory.NewKey(KeyAlgorithm.ES256);
            var chain = await order.Generate(new CsrInfo { CommonName = request.Domain }, key);
            return new AcmeCertificate(chain.ToPem(), key.ToPem());
        }
        catch (AcmeRequestException e)
        {
            throw new AcmeException(Explain(e.Error?.Detail ?? e.Message, request), e);
        }
        finally
        {
            challenges.Clear();
        }
    }

    /// <summary>Let's Encrypt's reason, then what usually causes it.</summary>
    private static string Explain(string? detail, AcmeRequest request)
    {
        var said = string.IsNullOrWhiteSpace(detail) ? "" : "Let's Encrypt said: " + detail.Trim() + " ";
        var lower = (detail ?? "").ToLowerInvariant();
        string hint;
        if (lower.Contains("forbidden by policy") || lower.Contains("rejectedidentifier") || lower.Contains("invalid public suffix") || lower.Contains("public suffix"))
            hint = "Let's Encrypt only issues certificates for domain names you own on the public internet. Use your own domain, or a free dynamic DNS name.";
        else if (lower.Contains("ratelimit") || lower.Contains("too many"))
            hint = "Let's Encrypt is limiting requests for this domain. Wait before trying again, and use the test servers while setting up.";
        else if (lower.Contains("dns") || lower.Contains("no valid ip"))
            hint = $"Check that {request.Domain} points at this network's public IP address.";
        else
            hint = $"Check that {request.Domain} points at this network's public IP address, and that port 80 on your router is forwarded to this PC's challenge port (shown above), with the firewall allowing it.";
        return said + hint;
    }
}
