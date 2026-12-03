// SPDX-License-Identifier: BUSL-1.1
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Helios.Data;
using Helios.Domain;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Helios.Tests.Integration;

/// <summary>Runs the real host against a throwaway SQLite file.</summary>
public sealed class SetupEndpointTests : IDisposable
{
    private const string GoodPassword = "correct horse battery";
    private readonly string _dir = Directory.CreateTempSubdirectory("helios-test-").FullName;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public SetupEndpointTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting("Helios:DatabasePath", Path.Combine(_dir, "helios.db")));
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        SqliteConnection.ClearAllPools(); // release the file so the folder can be deleted on Windows
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private async Task<JsonElement> StatusAsync() =>
        await _client.GetFromJsonAsync<JsonElement>("/api/setup/status");

    [Fact]
    public async Task Fresh_host_reports_setup_incomplete_and_the_current_legal_version()
    {
        var status = await StatusAsync();

        Assert.False(status.GetProperty("setupComplete").GetBoolean());
        Assert.Equal(LegalNotice.CurrentVersion, status.GetProperty("legalVersion").GetString());
    }

    [Fact]
    public async Task Setup_without_accepting_terms_is_rejected_and_creates_nothing()
    {
        var response = await _client.PostAsJsonAsync("/api/setup",
            new { userName = "admin", password = GoodPassword, acceptTerms = false });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("acceptTerms", await response.Content.ReadAsStringAsync());
        Assert.False((await StatusAsync()).GetProperty("setupComplete").GetBoolean());
    }

    [Theory]
    [InlineData("admin", "short")]
    [InlineData("a", "correct horse battery")]
    [InlineData("bad name!", "correct horse battery")]
    public async Task Setup_with_invalid_credentials_is_rejected(string userName, string password)
    {
        var response = await _client.PostAsJsonAsync("/api/setup",
            new { userName, password, acceptTerms = true });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False((await StatusAsync()).GetProperty("setupComplete").GetBoolean());
    }

    [Fact]
    public async Task Valid_setup_stores_a_hashed_password_and_the_accepted_legal_version()
    {
        var response = await _client.PostAsJsonAsync("/api/setup",
            new { userName = "  admin  ", password = GoodPassword, acceptTerms = true });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True((await StatusAsync()).GetProperty("setupComplete").GetBoolean());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<HeliosDbContext>();
        var user = await db.Users.SingleAsync();
        Assert.Equal("admin", user.UserName);
        Assert.True(user.IsAdmin);
        Assert.NotEmpty(user.PasswordHash);
        Assert.DoesNotContain(GoodPassword, user.PasswordHash);

        var acceptance = await db.TermsAcceptances.SingleAsync();
        Assert.Equal(user.Id, acceptance.UserId);
        Assert.Equal(LegalNotice.CurrentVersion, acceptance.LegalVersion);
    }

    [Fact]
    public async Task Second_setup_is_refused_once_the_host_is_set_up()
    {
        var body = new { userName = "admin", password = GoodPassword, acceptTerms = true };
        Assert.Equal(HttpStatusCode.Created, (await _client.PostAsJsonAsync("/api/setup", body)).StatusCode);

        var second = await _client.PostAsJsonAsync("/api/setup", new { userName = "other", password = GoodPassword, acceptTerms = true });

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }
}
