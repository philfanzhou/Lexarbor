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

public class AdminHostedLoginTokenValidationTests : AdminHostedLoginTestBase
{

    // Declared tolerances of the framework handler's standard OIDC validation (the replaced
    // package applied some of them too): a token_type the response carries is not interpreted,
    // a scope echo beyond the request is not client-policed, and both defects complete the
    // sign-in. A body that is not JSON at all stays a sign-in failure (see the failed-callback
    // matrix).
    [Theory]
    [InlineData("token-type")]
    [InlineData("scope")]
    public async Task FrameworkToleratedTokenResponses_CompleteSignIn(string defect)
    {
        using var f = new Fixture();
        var t = await f.Start(); f.Authority.TokenDefect = defect;
        using var response = await f.Callback(t);
        Assert.Equal("/#/books", response.Headers.Location!.OriginalString);
        using var scope = f.Host.Services.CreateScope();
        Assert.Single(await scope.ServiceProvider.GetRequiredService<VocabularyDbContext>().AdminSessions.ToListAsync(Ct));
    }

    // The ID token is validated by the framework handler against the published JWKS; the
    // access token is re-verified through the host's JwtBearer trust at the pre-sign-in gate
    // and again in the session store. Each defect below must fail one of those paths before
    // any session is written. The framework's protocol validator demands a present iat claim,
    // so that defect is rejected here even though the replaced package tolerated it.
    [Theory]
    [InlineData("id", "aud")]
    [InlineData("access", "aud")]
    [InlineData("id", "iss")]
    [InlineData("access", "iss")]
    [InlineData("id", "signature")]
    [InlineData("access", "signature")]
    [InlineData("id", "missing-iat")]
    [InlineData("id", "missing-exp")]
    [InlineData("id", "missing-sub")]
    [InlineData("id", "empty-sub")]
    [InlineData("access", "missing-sub")]
    [InlineData("id", "alg")]
    [InlineData("access", "alg")]
    [InlineData("access", "nbf")]
    public async Task BothRealJwtTrustPaths_MustPassBeforeSignIn(string kind, string defect)
    {
        using var f = new Fixture(); var t = await f.Start(); f.Authority.TokenDefect = kind + ":" + defect;
        using var response = await f.Callback(t); Failure(response, "sign_in_failed"); Assert.Equal(1, f.TokenPosts);
        using var scope = f.Host.Services.CreateScope(); Assert.Empty(await scope.ServiceProvider.GetRequiredService<VocabularyDbContext>().AdminSessions.ToListAsync(Ct));
        f.AssertSafeLogs(t);
    }

    // Standard OIDC tolerance of the framework paths: a key selected without kid (the single
    // published key), a multi-valued audience containing the client, repeated members inside
    // a compact JWT (last value wins), a missing access-token nbf, and boundary lifetimes
    // inside the documented 30-second clock tolerance all complete the sign-in.
    [Theory]
    [InlineData("id", "kid")]
    [InlineData("access", "kid")]
    [InlineData("id", "typ")]
    [InlineData("access", "typ")]
    [InlineData("id", "missing-nbf")]
    [InlineData("access", "missing-nbf")]
    [InlineData("id", "duplicate-iat")]
    [InlineData("id", "duplicate-nonce")]
    [InlineData("id", "duplicate-sub")]
    [InlineData("access", "duplicate-sub")]
    [InlineData("access", "duplicate-exp")]
    [InlineData("id", "extra-aud")]
    [InlineData("access", "extra-aud")]
    [InlineData("id", "exp")]
    [InlineData("access", "exp")]
    [InlineData("access", "iat")]
    [InlineData("id", "sub")]
    public async Task StandardOidcTolerance_StillSignsIn(string kind, string defect)
    {
        using var f = new Fixture(); var t = await f.Start(); f.Authority.TokenDefect = kind + ":" + defect;
        using var response = await f.Callback(t);
        Assert.Equal("/#/books", response.Headers.Location!.OriginalString);
        using var scope = f.Host.Services.CreateScope();
        Assert.Single(await scope.ServiceProvider.GetRequiredService<VocabularyDbContext>().AdminSessions.ToListAsync(Ct));
    }

}
