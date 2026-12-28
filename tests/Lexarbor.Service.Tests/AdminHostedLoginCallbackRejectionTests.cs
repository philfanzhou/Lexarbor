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

public class AdminHostedLoginCallbackRejectionTests : AdminHostedLoginTestBase
{

    // The strict authorization-response shape is checked on the raw query before the
    // framework consumes any correlation state, so every shape defect below leaves the
    // browser's carrier cookies intact and its handshake replayable; the correlation-binding
    // and redemption defects consume the one-time carrier cookies with the response.
    [Theory]
    [InlineData("state", "sign_in_failed", false)]
    [InlineData("browser", "sign_in_failed", true)]
    [InlineData("issuer", "sign_in_failed", false)]
    [InlineData("duplicate-state", "sign_in_failed", false)]
    [InlineData("duplicate-code", "sign_in_failed", false)]
    [InlineData("duplicate-issuer", "sign_in_failed", false)]
    [InlineData("both", "canceled", true)]
    [InlineData("no-result", "sign_in_failed", false)]
    [InlineData("malformed-code", "sign_in_failed", true)]
    [InlineData("unknown-error", "sign_in_failed", true)]
    [InlineData("duplicate-error", "sign_in_failed", false)]
    public async Task InvalidCallback_NeverRedeemsOrDeletesAnotherTransaction(string defect, string reason, bool consumed)
    {
        using var f = new Fixture(); var t = await f.Start();
        var query = f.Query(t);
        var cookie = t.Cookie;
        switch (defect)
        {
            case "state": query = query.Replace(t.State, SignaCoreAuthorityStub.Code, StringComparison.Ordinal); break;
            case "browser": cookie = cookie.Split(';')[0].Split('=')[0] + "=" + SignaCoreAuthorityStub.Code; break;
            case "issuer": query = query.Replace(Uri.EscapeDataString(SignaCoreAuthorityStub.Issuer), Uri.EscapeDataString("https://evil.test"), StringComparison.Ordinal); break;
            case "duplicate-state": query += "&state=" + t.State; break;
            case "duplicate-code": query += "&code=" + SignaCoreAuthorityStub.Code; break;
            case "duplicate-issuer": query += "&iss=" + Uri.EscapeDataString(SignaCoreAuthorityStub.Issuer); break;
            case "both": query += "&error=access_denied"; break;
            case "no-result": query = query.Replace("&code=" + SignaCoreAuthorityStub.Code, "", StringComparison.Ordinal); break;
            case "malformed-code": query = query.Replace(SignaCoreAuthorityStub.Code, "sensitive-code-marker", StringComparison.Ordinal); break;
            case "unknown-error": query = f.Query(t, "sensitive-unknown-error-marker"); break;
            case "duplicate-error": query = f.Query(t, "access_denied") + "&error=access_denied"; break;
        }
        using var response = await f.Send(query, cookie);
        Failure(response, reason);
        // A rejection before the correlation consumption carries no session cookie at all;
        // every later shape deletes only the transaction's own carrier cookies.
        if (response.Headers.Contains("Set-Cookie"))
            Assert.DoesNotContain(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith(AdminSessionCookie.Name + "=", StringComparison.Ordinal));
        if (!consumed)
        {
            using var valid = await f.Callback(t);
            Assert.Equal("/#/books", valid.Headers.Location!.OriginalString);
        }
        else
        {
            // The browser's carrier cookie was deleted with the rejection, so its own
            // replay presents no binding and cannot complete the handshake.
            using var replay = await f.Send(f.Query(t), t.Cookies[0].Split('=')[0] + "=");
            Failure(replay, "sign_in_failed");
        }
        f.AssertSafeLogs(t);
    }

    [Theory]
    [InlineData("access_denied", "canceled")]
    [InlineData("invalid_scope", "sign_in_failed")]
    [InlineData("server_error", "provider_unavailable")]
    [InlineData("temporarily_unavailable", "provider_unavailable")]
    public async Task UpstreamErrors_ConsumeAndCleanOnlyOwnCookie(string error, string reason)
    {
        using var f = new Fixture(); var t = await f.Start(); var other = await f.Start();
        using var response = await f.Send(f.Query(t, error) + "&error_description=sensitive-description-marker", t.Cookie + "; " + other.Cookie);
        Failure(response, reason); Assert.Equal(0, f.TokenPosts);
        // The browser's own carrier cookies were deleted with the response, so its own
        // replay cannot complete the consumed handshake; the other browser's
        // transaction is untouched and independent.
        using var replay = await f.Send(f.Query(t), t.Cookies[0].Split('=')[0] + "=");
        Failure(replay, "sign_in_failed"); Assert.Equal(0, f.TokenPosts);
        using var independent = await f.Callback(other); Assert.Equal("/#/books", independent.Headers.Location!.OriginalString);
        f.AssertSafeLogs(t);
    }

    [Theory]
    [InlineData("nonadmin", "denied")]
    [InlineData("id-role", "denied")]
    [InlineData("nonce", "sign_in_failed")]
    [InlineData("network", "provider_unavailable")]
    [InlineData("timeout", "provider_unavailable")]
    [InlineData("307", "sign_in_failed")]
    [InlineData("308", "sign_in_failed")]
    [InlineData("missing-id", "sign_in_failed")]
    [InlineData("missing-access", "sign_in_failed")]
    [InlineData("malformed", "sign_in_failed")]
    [InlineData("invalid-grant", "sign_in_failed")]
    [InlineData("expires", "sign_in_failed")]
    [InlineData("oversize-token", "sign_in_failed")]
    [InlineData("oversize-body", "sign_in_failed")]
    [InlineData("bad-token", "sign_in_failed")]
    public async Task FailedCallback_PreservesBothExistingSessionKinds(string defect, string reason)
    {
        using var f = new Fixture();
        var old = await f.Seed(); var legacy = f.Authority.Token("JWT", f.Authority.AccessClaims("admin"));
        var t = await f.Start(); f.Authority.TokenDefect = defect;
        using var response = await f.Callback(t, f.Cookie(old) + "; lexarborAdmin=" + legacy);
        Failure(response, reason);
        using var existing = await f.Send("/admin/auth/session", f.Cookie(old)); Assert.Equal(HttpStatusCode.OK, existing.StatusCode);
        // The legacy password-login JWT cookie authenticates nothing anymore.
        using var oldSession = await f.Send("/admin/auth/session", "lexarborAdmin=" + legacy); Assert.Equal(HttpStatusCode.Unauthorized, oldSession.StatusCode);
        // The browser's carrier cookies were consumed with the failed attempt (the framework
        // deletes the correlation cookie with the response); an honest replay presents no
        // binding and cannot redeem the code again.
        using var replay = await f.Send(f.Query(t), t.Cookies[0].Split('=')[0] + "=");
        Failure(replay, "sign_in_failed"); Assert.Equal(1, f.TokenPosts);
        f.AssertSafeLogs(t);
    }

}
