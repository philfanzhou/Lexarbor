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

public class AdminHostedLoginRuntimeTests : AdminHostedLoginTestBase
{

    [Fact]
    public async Task ConcurrentCallbacks_OnePostPerTransactionAndIndependentSignIns()
    {
        using var f = new Fixture();
        var starts = await Task.WhenAll(f.Start(), f.Start()); var first = starts[0]; var second = starts[1];
        Assert.NotEqual(first.State, second.State); Assert.NotEqual(first.Cookie, second.Cookie);
        f.Authority.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var one = f.Callback(first); await f.Authority.Entered.Task.WaitAsync(Ct);
        // The replay races the held redemption over the same handshake: the authority's own
        // one-time code (keyed to the handshake's verifier) refuses the second use, and the
        // refused attempt answers the fixed failure without touching the pending session.
        using var replay = await f.Callback(first); Failure(replay, "sign_in_failed"); Assert.Equal(2, f.TokenPosts);
        var two = f.Callback(second);
        while (f.TokenPosts < 3) await Task.Delay(10, Ct);
        f.Authority.Gate.SetResult(); using var r1 = await one; using var r2 = await two;
        Assert.Equal("/#/books", r1.Headers.Location!.OriginalString); Assert.Equal("/#/books", r2.Headers.Location!.OriginalString);
        using var scope = f.Host.Services.CreateScope(); Assert.Equal(2, await scope.ServiceProvider.GetRequiredService<VocabularyDbContext>().AdminSessions.CountAsync(Ct));
        Assert.NotEqual(r1.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(AdminSessionCookie.Name + "=", StringComparison.Ordinal)), r2.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(AdminSessionCookie.Name + "=", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("")]
    [InlineData("{\"username\":\"sensitive-password-marker\",\"password\":\"sensitive-password-marker\"}")]
    public async Task DeletedPasswordRoute_RejectsLikeUnknownAdminRoute(string body)
    {
        using var f = new Fixture();
        using var response = await f.Client.PostAsync("/admin/auth/login", new StringContent(body, Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("Authentication is required.", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(0, f.TokenPosts);
        Assert.DoesNotContain(f.Logs.Messages, l => l.Contains("sensitive-password-marker", StringComparison.Ordinal));
        var handle = await f.Seed();
        // Without the antiforgery token the write fails the session boundary itself.
        using var csrf = await f.Send("/admin/auth/login", f.Cookie(handle), "POST", new StringContent(body));
        Assert.Equal(HttpStatusCode.Unauthorized, csrf.StatusCode);
        using var notFound = await f.Send("/admin/auth/login", f.Cookie(handle), "POST", new StringContent(body), csrf: true);
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.Contains("Admin endpoint was not found.", await notFound.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task StartSharesIpQuotaAndRetryAfter_LoginRouteIsNotMetered()
    {
        using var f = new Fixture(new Dictionary<string, string?> { ["RateLimits:AdminLogin:Enabled"] = "true", ["RateLimits:AdminLogin:PermitLimit"] = "2", ["RateLimits:AdminLogin:WindowSeconds"] = "300" });
        f.Client.DefaultRequestHeaders.Add(VocabularyWebApplicationFactory.ClientAddressHeader, "203.0.113.8");
        using var start = await f.Client.GetAsync("/admin/auth/start", Ct); Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        using var second = await f.Client.GetAsync("/admin/auth/start", Ct); Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        // The deleted password route is no longer part of the anonymous login surface.
        using var login = await f.Client.PostAsync("/admin/auth/login", new StringContent(""), Ct); Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        using var limited = await f.Client.GetAsync("/admin/auth/start", Ct); Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter); Assert.Equal("no-store", limited.Headers.CacheControl!.ToString());
        f.Client.DefaultRequestHeaders.Remove(VocabularyWebApplicationFactory.ClientAddressHeader);
        f.Client.DefaultRequestHeaders.Add(VocabularyWebApplicationFactory.ClientAddressHeader, "203.0.113.9");
        using var other = await f.Client.GetAsync("/admin/auth/start", Ct); Assert.Equal(HttpStatusCode.Redirect, other.StatusCode);
    }

    // ASP.NET Core routing matches a literal route case-insensitively and with one
    // optional trailing slash, so every form below runs the same admin catch-all
    // and must carry the same guarantees as the canonical path. The method probe
    // was deleted with the password form; hosted login is the only sign-in.
    [Theory]
    [InlineData("/admin/auth/method")]
    [InlineData("/admin/auth/method/")]
    [InlineData("/ADMIN/AUTH/METHOD")]
    [InlineData("/Admin/Auth/Method/")]
    public async Task DeletedMethodRouteForms_AllBehaveAsUnknownAdminRoute(string path)
    {
        using var f = new Fixture();
        using var anonymous = await f.Client.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Contains("Authentication is required.", await anonymous.Content.ReadAsStringAsync(Ct));
        Assert.Equal(0, f.TokenPosts);
        var handle = await f.Seed();
        using var notFound = await f.Send(path, f.Cookie(handle));
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Assert.Contains("Admin endpoint was not found.", await notFound.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("/admin/auth/start")]
    [InlineData("/admin/auth/start/")]
    [InlineData("/ADMIN/AUTH/START")]
    [InlineData("/Admin/Auth/Start/")]
    public async Task StartRouteForms_CarryNoStoreAndCreateTransaction(string path)
    {
        using var f = new Fixture();
        using var response = await f.Client.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal(2, response.Headers.GetValues("Set-Cookie").Count());
        Assert.Equal(0, f.TokenPosts);
    }

    [Theory]
    [InlineData("/admin/auth/callback")]
    [InlineData("/ADMIN/AUTH/CALLBACK")]
    public async Task CallbackRouteForms_CarrySafetyHeadersOnSuccessAndFailure(string path)
    {
        using var f = new Fixture();
        using var invalid = await f.Client.GetAsync(path + "?code=sensitive-code-marker", Ct);
        Failure(invalid, "sign_in_failed"); Assert.Equal(0, f.TokenPosts); SafetyHeaders(invalid);
        var canceled = await f.Start();
        using var cancel = await f.Send(f.Query(canceled, "access_denied", path), canceled.Cookie);
        Failure(cancel, "canceled"); SafetyHeaders(cancel);
        var success = await f.Start();
        using var signedIn = await f.Send(f.Query(success, path: path), success.Cookie);
        Assert.Equal("/#/books", signedIn.Headers.Location!.OriginalString);
        SafetyHeaders(signedIn);
        Assert.Equal(1, f.TokenPosts);
        Assert.Contains(signedIn.Headers.GetValues("Set-Cookie"), s => s.StartsWith(success.Cookies[0].Split('=')[0] + "=;", StringComparison.Ordinal));
        f.AssertSafeLogs(success);
    }

    // Declared difference of the framework handler: the callback is intercepted by its exact
    // configured path, not by the router's trailing-slash-insensitive literal matching. The
    // non-canonical forms stay on the authenticated admin catch-all — the same fixed 401 and
    // security-header baseline as any unknown /admin route, with no redemption.
    [Theory]
    [InlineData("/admin/auth/callback/")]
    [InlineData("/Admin/Auth/Callback/")]
    public async Task TrailingSlashCallbackForms_KeepAdminCatchallBehavior(string path)
    {
        using var f = new Fixture();
        using var response = await f.Client.GetAsync(path + "?code=sensitive-code-marker", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("Authentication is required.", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal(0, f.TokenPosts);
    }

    // Restricted normalization must not claim paths routing itself rejects: a double
    // trailing slash or an extra segment stays on the authenticated admin catchall.
    [Theory]
    [InlineData("/admin/auth/login//")]
    [InlineData("/admin/auth/login/extra")]
    public async Task NonRouteForms_KeepAdminCatchallBehavior(string path)
    {
        using var f = new Fixture();
        using var response = await f.Client.PostAsync(path, new StringContent("{broken", Encoding.UTF8, "application/json"), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("Authentication is required.", await response.Content.ReadAsStringAsync(Ct));
        using var method = await f.Client.GetAsync("/admin/auth/method//", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, method.StatusCode);
        // The catch-all is part of the /admin surface, so its answers carry the
        // shared security response-header baseline.
        Assert.Equal("no-store", method.Headers.CacheControl!.ToString());
        Assert.Equal(0, f.TokenPosts);
    }

    [Fact]
    public async Task StartRouteForms_ShareIpQuotaAndRetryAfter()
    {
        using var f = new Fixture(new Dictionary<string, string?> { ["RateLimits:AdminLogin:Enabled"] = "true", ["RateLimits:AdminLogin:PermitLimit"] = "2", ["RateLimits:AdminLogin:WindowSeconds"] = "300" });
        f.Client.DefaultRequestHeaders.Add(VocabularyWebApplicationFactory.ClientAddressHeader, "203.0.113.10");
        using var start = await f.Client.GetAsync("/admin/auth/start/", Ct); Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        using var second = await f.Client.GetAsync("/admin/auth/start", Ct); Assert.Equal(HttpStatusCode.Redirect, second.StatusCode);
        using var limited = await f.Client.GetAsync("/ADMIN/AUTH/START", Ct); Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter); Assert.Equal("no-store", limited.Headers.CacheControl!.ToString());
        f.Client.DefaultRequestHeaders.Remove(VocabularyWebApplicationFactory.ClientAddressHeader);
        f.Client.DefaultRequestHeaders.Add(VocabularyWebApplicationFactory.ClientAddressHeader, "203.0.113.11");
        using var other = await f.Client.GetAsync("/admin/auth/start/", Ct); Assert.Equal(HttpStatusCode.Redirect, other.StatusCode);
    }

    [Theory]
    [InlineData("failure", 500, true)]
    [InlineData("busy", 503, true)]
    [InlineData("cancel", 0, true)]
    [InlineData("lost-commit", 500, true)]
    public async Task ActualStorageFaults_PreservePrecommitAndNeverRetryUnknownCommit(string mode, int status, bool oldSurvives)
    {
        var fault = new WriteFault(mode);
        using var f = new Fixture(interceptors: [fault, new CommitFault(fault, mode)]);
        var old = await f.Seed(); var t = await f.Start(); fault.Enabled = true;
        if (mode == "cancel")
        {
            // A cancelled storage write aborts the request's own leg: no session
            // cookie is delivered, no audit row exists, and the replay cannot
            // complete the consumed handshake.
            try
            {
                using var aborted = await f.Callback(t, f.Cookie(old));
                if (aborted.Headers.Contains("Set-Cookie"))
                    Assert.DoesNotContain(aborted.Headers.GetValues("Set-Cookie"),
                        c => c.StartsWith(AdminSessionCookie.Name + "=", StringComparison.Ordinal));
            }
            catch (OperationCanceledException)
            {
            }
            fault.Enabled = false;
            // The cancelled write never replaced anything: the old session survives.
            using var cancelled = await f.Send("/admin/auth/session", f.Cookie(old));
            Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
            using var replayAfterCancel = await f.Callback(t); Failure(replayAfterCancel, "sign_in_failed");
            return;
        }
        using var response = await f.Callback(t, f.Cookie(old));
        Assert.Equal(status, (int)response.StatusCode);
        Assert.DoesNotContain(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith(AdminSessionCookie.Name + "=", StringComparison.Ordinal));
        if (status == 503) Assert.NotNull(response.Headers.RetryAfter);
        fault.Enabled = false;
        using var existing = await f.Send("/admin/auth/session", f.Cookie(old));
        Assert.Equal(oldSurvives ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, existing.StatusCode);
        // The browser's carrier cookies were consumed with the failed attempt: an honest
        // replay presents no binding, never re-attempts the exchange, and the failed write is
        // never retried.
        using var replay = await f.Send(f.Query(t), t.Cookies[0].Split('=')[0] + "=");
        Failure(replay, "sign_in_failed"); Assert.Equal(1, f.TokenPosts);
        using var scope = f.Host.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<VocabularyDbContext>().AdminSessions.CountAsync(Ct));
        Assert.DoesNotContain(f.Logs.Messages, l => l.Contains("synthetic-storage-secret-marker", StringComparison.Ordinal));
        f.AssertSafeLogs(t);
    }

    [Fact]
    public async Task DisconnectDuringExchange_ConsumesWithoutChangingExistingSession()
    {
        using var f = new Fixture(); var old = await f.Seed(); var t = await f.Start();
        f.Authority.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var request = new HttpRequestMessage(HttpMethod.Get, f.Query(t));
        request.Headers.Add("Cookie", t.Cookie + "; " + f.Cookie(old));
        var sending = f.Client.SendAsync(request, cancel.Token);
        await f.Authority.Entered.Task.WaitAsync(Ct); cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        f.Authority.Gate.TrySetResult();
        using var existing = await f.Send("/admin/auth/session", f.Cookie(old));
        Assert.Equal(HttpStatusCode.OK, existing.StatusCode);
        // The browser's carrier cookies were consumed with the aborted attempt, and the code
        // was redeemed with it: an honest replay presents no binding and never re-attempts the
        // exchange.
        using var replay = await f.Send(f.Query(t), t.Cookies[0].Split('=')[0] + "=");
        Failure(replay, "sign_in_failed"); Assert.Equal(1, f.TokenPosts);
        f.AssertSafeLogs(t);
    }

    [Fact]
    public async Task CodeMode_PreservesSessionPriorityCsrfAndHealth()
    {
        using var f = new Fixture(); var old = await f.Seed();
        var bearerStudent = f.Authority.Token("at+jwt", f.Authority.AccessClaims("student"));
        var legacyAdmin = f.Authority.Token("JWT", f.Authority.AccessClaims());
        var cookies = f.Cookie(old) + "; lexarborAdmin=" + legacyAdmin;
        var request = new HttpRequestMessage(HttpMethod.Get, "/admin/auth/session"); request.Headers.Add("Cookie", cookies);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerStudent);
        using var denied = await f.Client.SendAsync(request, Ct); Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var invalidNew = await f.Send("/admin/auth/session", AdminSessionCookie.Name + "=bad; lexarborAdmin=" + legacyAdmin); Assert.Equal(HttpStatusCode.Unauthorized, invalidNew.StatusCode);
        // The session boundary keeps the CSRF rejection inside the session authentication
        // itself: an unsafe session-authenticated write without the antiforgery credential
        // answers the fixed 401, exactly like the replaced slice.
        using var csrf = await f.Send("/admin/vocabulary-books", cookies, "POST", JsonContent.Create(new { bookName = "CSRF", status = true })); Assert.Equal(HttpStatusCode.Unauthorized, csrf.StatusCode);
        Assert.Contains("Authentication is required.", await csrf.Content.ReadAsStringAsync(Ct));
        using var publicApi = await f.Client.GetAsync("/api/vocabulary-books/all", Ct); Assert.Equal(HttpStatusCode.Unauthorized, publicApi.StatusCode);
        using var health = await f.Client.GetAsync("/health", Ct); Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        f.AssertSafeLogs(await f.Start());
    }

    [Fact]
    public async Task DefaultRegisteredLogging_DoesNotProjectCallbackOrTokenMaterial()
    {
        using var f = new Fixture(new Dictionary<string, string?>
        {
            ["Logging:LogLevel:Default"] = "Information",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Warning"
        });
        var t = await f.Start(); using var callback = await f.Callback(t);
        Assert.Equal("/#/books", callback.Headers.Location!.OriginalString); f.AssertSafeLogs(t);
    }

    [Fact]
    public async Task CancelledCallback_NeverRedeemsAndTheBrowserMayStillCompleteOnce()
    {
        using var f = new Fixture(); var t = await f.Start();
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        try
        {
            await f.Host.Server.SendAsync(context =>
            {
                var uri = new Uri("https://lexarbor.test" + f.Query(t));
                context.Request.Method = "GET"; context.Request.Path = uri.AbsolutePath;
                context.Request.QueryString = new QueryString(uri.Query); context.Request.Headers.Cookie = t.Cookie;
                context.RequestAborted = cancel.Token;
            }, Ct);
        }
        catch (OperationCanceledException)
        {
            // The aborted request may end in its own cancellation or in the fixed failure
            // redirect; both leave no session behind.
        }
        // An already-aborted request no longer even starts the token call (the correlation
        // handler mounts ahead of the exchange client): zero posts and no session.
        Assert.Equal(0, f.TokenPosts);
        // Declared difference from the replaced slice: the framework consumes no server-side
        // state when the request aborts mid-flight, so the browser still holds its carrier
        // cookies and the authority's one-time code — the sign-in completes on the next
        // navigation, exactly once.
        using var completed = await f.Callback(t);
        Assert.Equal("/#/books", completed.Headers.Location!.OriginalString);
        Assert.Equal(1, f.TokenPosts);
        // The authority's one-time code (keyed to the handshake's verifier) refuses the
        // second redemption: every later attempt lands on the fixed failure.
        using var replay = await f.Callback(t);
        Failure(replay, "sign_in_failed");
        Assert.Equal(2, f.TokenPosts);
        f.AssertSafeLogs(t);
    }

}
