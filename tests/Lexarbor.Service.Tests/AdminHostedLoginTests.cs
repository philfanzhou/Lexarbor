using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lexarbor.Database;
using Lexarbor.Host.Authentication;
using Lexarbor.Service.Tests.HostedLogin;
using Lexarbor.Service.Tests.TestInfrastructure;
using Lexarbor.Tests.Shared;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Lexarbor.Service.Tests;

public class AdminHostedLoginTests : AdminHostedLoginTestBase
{

    [Fact]
    public async Task RealCodeFlow_UsesExactFormEncryptedSessionAndAdminReadWrite()
    {
        using var f = new Fixture();
        var t = await f.Start("/books/book_1/words");
        Assert.Equal(8, t.Parameters.Count);
        Assert.All(t.Parameters, pair => Assert.Single(pair.Value));
        Assert.Equal("code", t.Parameters["response_type"]);
        Assert.Equal(SignaCoreAuthorityStub.Redirect, t.Parameters["redirect_uri"]);
        Assert.Equal("openid profile", t.Parameters["scope"]);
        Assert.Equal("S256", t.Parameters["code_challenge_method"]);
        // The code flow's standard response mode is query, and the handler correctly omits
        // the response_mode parameter for it: the authorize redirect carries exactly the
        // eight parameters of the replaced slice's wire contract.
        Assert.DoesNotContain("response_mode", t.Parameters.Keys);
        Assert.DoesNotContain("x-client-SKU", t.Parameters.Keys);
        // The framework's carrier cookies (correlation and nonce): HttpOnly, Lax, scoped to
        // the callback path and bounded by the replaced slice's five-minute handshake window.
        Assert.Equal(2, t.Cookies.Length);
        Assert.Contains(t.Cookies, cookie => cookie.StartsWith(".AspNetCore.Correlation.", StringComparison.Ordinal));
        Assert.Contains(t.Cookies, cookie => cookie.StartsWith(".AspNetCore.OpenIdConnect.Nonce.", StringComparison.Ordinal));
        foreach (var raw in t.SetCookies)
        {
            Assert.Contains("secure", raw, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", raw, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", raw, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/admin/auth/callback", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("domain=", raw, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("expires=", raw, StringComparison.OrdinalIgnoreCase);
        }
        using var callback = await f.Send(f.Query(t) + "&returnUrl=https%3A%2F%2Fevil.test%2Fignored", t.Cookie);
        Assert.Equal("/#/books/book_1/words", callback.Headers.Location!.OriginalString);
        Assert.Equal("no-store", callback.Headers.CacheControl!.ToString());
        Assert.Equal("no-referrer", callback.Headers.GetValues("Referrer-Policy").Single());
        var cookie = callback.Headers.GetValues("Set-Cookie").Single(s => s.StartsWith(AdminSessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0];
        Assert.DoesNotContain(f.LastAccess, cookie); Assert.DoesNotContain(f.LastId, cookie);
        // Both single-use carrier cookies are deleted with the completed sign-in.
        Assert.Contains(callback.Headers.GetValues("Set-Cookie"), s => s.StartsWith(t.Cookies[0].Split('=')[0] + "=;", StringComparison.Ordinal));
        Assert.Contains(callback.Headers.GetValues("Set-Cookie"), s => s.StartsWith(t.Cookies[1].Split('=')[0] + "=;", StringComparison.Ordinal));
        using var session = await f.Send("/admin/auth/session", cookie);
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        Assert.Contains("access-user", await session.Content.ReadAsStringAsync(Ct));
        using var read = await f.Send("/admin/vocabulary-books", cookie);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var write = await f.Send("/admin/vocabulary-books", cookie, "POST", JsonContent.Create(new { bookName = "Hosted book", status = true }), csrf: true);
        Assert.Equal(HttpStatusCode.OK, write.StatusCode);
        Assert.Equal(1, f.TokenPosts);
        Assert.Equal(SignaCoreAuthorityStub.Code, f.TokenForm["code"]);
        Assert.Equal("authorization_code", f.TokenForm["grant_type"]);
        Assert.Equal(SignaCoreAuthorityStub.Redirect, f.TokenForm["redirect_uri"]);
        // client_secret_post: the framework's default client authentication. The secret rides
        // the form of the confidential backchannel request and never reaches the browser.
        Assert.Equal(6, f.TokenForm.Count);
        Assert.Equal("client-id", f.TokenForm["client_id"]);
        Assert.Equal(SignaCoreAuthorityStub.Secret, f.TokenForm["client_secret"]);
        Assert.Null(f.Authority.LastAuthorizationHeader);
        Assert.Equal(t.Parameters["code_challenge"], WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(f.TokenForm["code_verifier"]))));
        using var scope = f.Host.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<VocabularyDbContext>().AdminSessions.SingleAsync(Ct);
        Assert.DoesNotContain(f.LastAccess, row.ProtectedPayload); Assert.DoesNotContain(f.LastId, row.ProtectedPayload);
        var saved = await scope.ServiceProvider.GetRequiredService<AdminSessionStore>().ReadAsync(AdminSessionTestCookieReads.HandleOf(f.Host.Services, cookie), Ct);
        Assert.Equal(f.LastId, saved!.IdToken); Assert.Equal(f.LastAccess, saved.AccessToken);
        f.AssertSafeLogs(t);
    }

    [Fact]
    public async Task InternalOidcCalls_CarryTheRequestCorrelationId()
    {
        // The token exchange is the canonical internal service call: a request
        // that arrives with a correlation id passes the very same id to the
        // identity provider, so one id follows an administrator's sign-in across both
        // logs. The id is log-correlation material only, exactly as documented.
        using var f = new Fixture();
        var t = await f.Start();
        using var callback = await f.Send(f.Query(t), t.Cookie, correlationId: "correlation-marker-42");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);

        Assert.Equal(1, f.TokenPosts);
        Assert.Equal("correlation-marker-42", f.Authority.LastCorrelationId);
    }

    [Fact]
    public async Task InternalOidcCalls_WithoutInboundIdCarryTheAssignedOne()
    {
        // Without an inbound header the ServiceMantle middleware assigns one
        // per request; the internal call still carries an id — the assigned
        // one, the same value the response echoes back.
        using var f = new Fixture();
        var t = await f.Start();
        using var callback = await f.Send(f.Query(t), t.Cookie);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);

        Assert.Equal(1, f.TokenPosts);
        var assigned = callback.Headers.GetValues("x-correlation-id").Single();
        Assert.NotEmpty(assigned);
        Assert.Equal(assigned, f.Authority.LastCorrelationId);
    }

    [Theory]
    [InlineData(null, 302)]
    [InlineData("/books", 302)]
    [InlineData("/settings", 302)]
    [InlineData("/settings/audio-storage", 302)]
    [InlineData("/settings/review", 302)]
    [InlineData("/settings/text", 302)]
    [InlineData("/settings/speech", 302)]
    [InlineData("/settings/background", 302)]
    [InlineData("/settings/unknown", 400)]
    [InlineData("/settings/review/", 400)]
    [InlineData("/settings/review?next=https://evil.test", 400)]
    [InlineData("/enrichment", 302)]
    [InlineData("/#/enrichment", 302)]
    [InlineData("/enrichment/", 400)]
    [InlineData("/Enrichment", 400)]
    [InlineData("/enrichment?wordId=x", 400)]
    [InlineData("/enrichment#x", 400)]
    [InlineData("/enrichment%2f", 400)]
    [InlineData("/%65nrichment", 400)]
    [InlineData("/enrichment\n", 400)]
    [InlineData("/enrichment\\other", 400)]
    [InlineData("//evil.test/enrichment", 400)]
    [InlineData("/books/book_1-X/audio", 400)]
    [InlineData("/#/books/book_1-X/audio", 400)]
    [InlineData("/books/../audio", 400)]
    [InlineData("/books/a%2Fb/audio", 400)]
    [InlineData("/books/a/audio?x=1", 400)]
    [InlineData("/books/a/audio#x", 400)]
    [InlineData("/books/a/audio/", 400)]
    [InlineData("/books/a/audio\n", 400)]
    [InlineData("/books/a/audio\r", 400)]
    [InlineData("/books/a\\b/audio", 400)]
    [InlineData("/books/a\n/audio", 400)]
    [InlineData("/books/中文/audio", 400)]
    [InlineData("/books/a/other", 400)]
    [InlineData("/%73ettings", 400)]
    [InlineData("/settings?x=1", 400)]
    [InlineData("/#/import/batch", 302)]
    [InlineData("https://evil.test", 400)]
    [InlineData("//evil.test", 400)]
    [InlineData("/books?x=1", 400)]
    [InlineData("/books%2Fbad", 400)]
    [InlineData("/books#bad", 400)]
    [InlineData("/books/../words", 400)]
    [InlineData("", 400)]
    public async Task Start_ReturnAllowlistDecodesOnlyTransportOnce(string? target, int status)
    {
        using var f = new Fixture();
        using var response = await f.Client.GetAsync("/admin/auth/start" + (target is null ? "" : "?returnUrl=" + Uri.EscapeDataString(target)), Ct);
        Assert.Equal(status, (int)response.StatusCode);
        if (status == 400) Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public void BookWordsReturnTarget_RequiresExactSafeIdLength()
    {
        var safe = "/books/" + new string('a', 128) + "/words";
        Assert.Equal("/#" + safe, AdminLoginReturnTarget.Normalize(safe));
        Assert.Null(AdminLoginReturnTarget.Normalize("/books/" + new string('a', 129) + "/words"));
        Assert.Null(AdminLoginReturnTarget.Normalize("/books//words"));
    }

    [Theory]
    [InlineData("/enrichment")]
    [InlineData("/#/enrichment")]
    public async Task EnrichmentReturn_RealCallbackUsesStoredExactTargetAndSession(string target)
    {
        using var f = new Fixture();
        var transaction = await f.Start(target);
        using var callback = await f.Send(f.Query(transaction) + "&returnUrl=https%3A%2F%2Fevil.test", transaction.Cookie);
        Assert.Equal("/#/enrichment", callback.Headers.Location!.OriginalString);
        var cookie = callback.Headers.GetValues("Set-Cookie").Single(s => s.StartsWith(AdminSessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0];
        using var state = await f.Send("/admin/enrichment/summary", cookie);
        Assert.Equal(HttpStatusCode.OK, state.StatusCode);
        Assert.Equal(1, f.TokenPosts);
        f.AssertSafeLogs(transaction);
    }

    [Theory]
    [InlineData("config", 503)]
    [InlineData("discovery", 502)]
    [InlineData("untrusted", 502)]
    [InlineData("duplicate-return", 400)]
    public async Task Start_FailsWithoutCorrelationCookieOrSession(string failure, int status)
    {
        var config = new Dictionary<string, string?>();
        if (failure == "config") config["AdminAuthentication:OidcCode:ClientSecret"] = "";
        using var f = new Fixture(config);
        f.Authority.DiscoveryFails = failure == "discovery";
        f.Authority.CrossOriginAuthorizationEndpoint = failure == "untrusted";
        using var response = await f.Client.GetAsync("/admin/auth/start" + (failure == "duplicate-return" ? "?returnUrl=/books&returnUrl=/books" : ""), Ct);
        Assert.Equal(status, (int)response.StatusCode); Assert.False(response.Headers.Contains("Set-Cookie")); Assert.Equal(0, f.TokenPosts);
        Assert.DoesNotContain(SignaCoreAuthorityStub.Secret, await response.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("https://lexarbor.test/admin/auth/callback?state=bad")]
    [InlineData("https://lexarbor.test/admin/auth/callback?x=1&x=2")]
    [InlineData("https://lexarbor.test/admin/auth/callback#f")]
    public async Task ConfiguredButIllegalRedirectUri_FailsStartup(string redirect)
    {
        // A configured but illegal protocol option is a startup failure — the
        // missing-versus-illegal split of the unconfigured mode. The plain-http form is no
        // longer illegal; its topology is covered positively by AdminHostedLoginPlainHttpTests.
        using var f = new Fixture(new Dictionary<string, string?> { ["AdminAuthentication:OidcCode:RedirectUri"] = redirect }, expectStartupFailure: true);
        Assert.True(f.StartupFailed);
    }

}

/// <summary>
/// Test-side reads of the opaque session cookie: unwraps the data-protected ticket the cookie
/// handler issues back into the server-side handle it names, for assertions that correlate a
/// presented cookie with the stored row.
/// </summary>
public static class AdminSessionTestCookieReads
{
    public static string HandleOf(IServiceProvider services, string cookie)
    {
        var value = cookie.Split(';', 2)[0].Split('=', 2)[1];
        var options = services.GetRequiredService<
            Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>>()
            .Get(AdminAuthenticationSource.SessionScheme);
        var ticket = options.TicketDataFormat.Unprotect(value);
        Assert.NotNull(ticket);
        return ticket!.Principal.FindFirst(AdminSessionTestCookie.SessionIdClaim)!.Value;
    }
}
