// SPDX-License-Identifier: BUSL-1.1
using System.Security.Cryptography;
using Helios.Host;

namespace Helios.Tests.Unit;

public class ChainRetryTests
{
    [Fact]
    public void A_chain_build_that_fails_once_or_twice_is_tried_again()
    {
        var calls = 0;
        var result = CertificateStore.RetryChainBuild(() =>
        {
            calls++;
            if (calls < 3) throw new CryptographicException("An unknown chain building error occurred.");
            return "ok";
        }, attempts: 3, delayMilliseconds: 0);

        Assert.Equal("ok", result);
        Assert.Equal(3, calls);
    }

    [Fact]
    public void A_chain_build_that_keeps_failing_gives_up_with_the_last_error()
    {
        var calls = 0;
        var error = Assert.Throws<CryptographicException>(() => CertificateStore.RetryChainBuild<string>(() =>
        {
            calls++;
            throw new CryptographicException("still failing");
        }, attempts: 3, delayMilliseconds: 0));

        Assert.Equal("still failing", error.Message);
        Assert.Equal(3, calls);
    }

    [Fact]
    public void Other_errors_are_not_retried()
    {
        var calls = 0;
        Assert.Throws<InvalidOperationException>(() => CertificateStore.RetryChainBuild<string>(() =>
        {
            calls++;
            throw new InvalidOperationException("a different problem");
        }, attempts: 3, delayMilliseconds: 0));

        Assert.Equal(1, calls);
    }

    [Fact]
    public void A_chain_that_can_never_be_built_gives_nothing_instead_of_an_error_so_the_certificate_is_still_served()
    {
        var calls = 0;
        var result = CertificateStore.RetryChainBuildOrNull<string>(() =>
        {
            calls++;
            throw new CryptographicException("An unknown chain building error occurred.");
        }, attempts: 4, delayMilliseconds: 0);

        Assert.Null(result);
        Assert.Equal(4, calls);
    }

    [Fact]
    public void A_chain_that_builds_late_is_still_used()
    {
        var calls = 0;
        var result = CertificateStore.RetryChainBuildOrNull(() =>
        {
            if (++calls < 3) throw new CryptographicException("not yet");
            return "built";
        }, attempts: 5, delayMilliseconds: 0);

        Assert.Equal("built", result);
    }
}
