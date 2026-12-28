using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lexarbor.Database;
using Lexarbor.Host.Authentication;
using Lexarbor.Service.Tests.TestInfrastructure;
using Lexarbor.Tests.Shared;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Lexarbor.Service.Tests.HostedLogin;

public abstract class AdminHostedLoginTestBase
{
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected static void Failure(HttpResponseMessage response, string reason)
    { Assert.Equal(HttpStatusCode.Redirect, response.StatusCode); Assert.Equal("/#/login?reason=" + reason, response.Headers.Location!.OriginalString); }

    protected static void SafetyHeaders(HttpResponseMessage response)
    {
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
    }
}

internal sealed class WriteFault(string mode) : DbCommandInterceptor
{
    public bool Enabled { get; set; }
    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (Enabled && command.CommandText.Contains("INSERT INTO admin_session", StringComparison.Ordinal))
        {
            if (mode == "cancel") throw new OperationCanceledException("synthetic-storage-secret-marker");
            if (mode is "failure" or "busy") throw (mode == "busy" ? SyntheticStorageErrors.Busy("synthetic-storage-secret-marker") : SyntheticStorageErrors.Failure("synthetic-storage-secret-marker"));
        }
        return ValueTask.FromResult(result);
    }
}
internal sealed class CommitFault(WriteFault fault, string mode) : DbTransactionInterceptor
{
    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (fault.Enabled && mode == "lost-commit") throw SyntheticStorageErrors.Failure("synthetic-storage-secret-marker");
        return Task.CompletedTask;
    }
}

internal sealed record Transaction(string State, string Nonce, string Cookie, string[] Cookies, string[] SetCookies, Dictionary<string, Microsoft.Extensions.Primitives.StringValues> Parameters);
internal sealed class Fixture : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public VocabularyWebApplicationFactory Base { get; }
    public WebApplicationFactory<Program> Host { get; }
    // Unassigned only on the expectStartupFailure path, where tests assert
    // StartupFailed and never send requests.
    public HttpClient Client { get; } = null!;
    public SignaCoreAuthorityStub Authority { get; }
    public Clock Clock { get; } = new();
    public Logs Logs { get; } = new();
    public bool StartupFailed { get; private set; }
    public Fixture(Dictionary<string, string?>? extra = null, string provider = "OidcCode",
        IInterceptor[]? interceptors = null, bool expectStartupFailure = false)
    {
        var config = new Dictionary<string, string?>
        {
            ["IdentityService:Authority"] = SignaCoreAuthorityStub.Issuer,
            ["IdentityService:Issuer"] = SignaCoreAuthorityStub.Issuer,
            ["IdentityService:Audience"] = "client-id",
            ["AdminAuthentication:OidcCode:ClientId"] = "client-id",
            ["AdminAuthentication:OidcCode:ClientSecret"] = SignaCoreAuthorityStub.Secret,
            ["AdminAuthentication:OidcCode:RedirectUri"] = SignaCoreAuthorityStub.Redirect,
            ["AdminAuthentication:OidcCode:Scope"] = "openid profile",
            ["AdminAuthentication:OidcCode:PostLogoutRedirectUri"] = SignaCoreAuthorityStub.PostLogoutRedirect,
            ["RateLimits:AdminLogin:Enabled"] = "false",
            ["Logging:LogLevel:Default"] = "Trace",
            ["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace",
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Trace"
        };
        if (extra is not null) foreach (var pair in extra) config[pair.Key] = pair.Value;
        Authority = new SignaCoreAuthorityStub(Clock);
        Base = new VocabularyWebApplicationFactory("Testing", true, provider, config);
        Host = Base.WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(Clock);
                // The store re-verifies the access token through the JwtBearer options; the
                // stub's RSA key signs those tokens, and the discovery metadata stays with the
                // stub so the handler's backchannel speaks only to it.
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    options.Authority = null; options.MetadataAddress = null!; options.ConfigurationManager = null!;
                    options.TokenValidationParameters.IssuerSigningKey = Authority.SigningKey;
                });
                services.AddHttpClient(AdminAuthenticationSource.OidcHttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Authority);
                if (interceptors is not null) services.AddDbContext<VocabularyDbContext>(o => o.AddInterceptors(interceptors));
            });
        });
        try
        {
            Client = Host.CreateClient(new() { BaseAddress = new Uri("https://lexarbor.test"), AllowAutoRedirect = false, HandleCookies = false });
            if (expectStartupFailure)
            {
                using var failing = Client.GetAsync("/health/live", Ct).GetAwaiter().GetResult();
                Assert.Fail("An illegal hosted-login configuration must fail host startup.");
            }
        }
        catch (OptionsValidationException)
        {
            StartupFailed = true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            // The test host surfaces a failed startup (host construction or start)
            // as its own disposal.
            StartupFailed = true;
        }
    }
    public async Task<Transaction> Start(string? target = "/books")
    {
        using var response = await Client.GetAsync("/admin/auth/start" + (target is null ? "" : "?returnUrl=" + Uri.EscapeDataString(target)), Ct);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        var parameters = QueryHelpers.ParseQuery(response.Headers.Location!.Query);
        var state = parameters["state"].ToString(); var nonce = parameters["nonce"].ToString();
        Authority.Challenges[parameters["code_challenge"].ToString()] = nonce;
        var setCookies = response.Headers.GetValues("Set-Cookie").ToArray();
        // Every carrier cookie of the handshake rides the callback request: the
        // framework's correlation and nonce cookies, both single-purpose.
        var cookies = setCookies.Select(cookie => cookie.Split(';')[0]).ToArray();
        return new(state, nonce, string.Join("; ", cookies), cookies, setCookies, parameters);
    }
    public string Query(Transaction t, string? error = null, string path = "/admin/auth/callback") => path + "?state=" + t.State + "&iss=" + Uri.EscapeDataString(SignaCoreAuthorityStub.Issuer)
        + (error is null ? "&code=" + SignaCoreAuthorityStub.Code : "&error=" + error);
    public Task<HttpResponseMessage> Callback(Transaction t, string extraCookie = "") => Send(Query(t), t.Cookie + (extraCookie.Length == 0 ? "" : "; " + extraCookie));
    public Task<HttpResponseMessage> Send(string path, string cookie = "", string method = "GET", HttpContent? body = null, bool csrf = false, string? correlationId = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = body };
        if (correlationId is not null) request.Headers.Add("x-correlation-id", correlationId);
        var cookies = new List<string>();
        if (cookie.Length > 0) cookies.Add(cookie);
        if (csrf)
        {
            if (_csrfPair is null) _csrfPair = FetchCsrf();
            request.Headers.Add(AdminTestAntiforgery.HeaderName, _csrfPair.Value.Token);
            cookies.Add(_csrfPair.Value.Cookie);
        }
        if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies));
        return Client.SendAsync(request, Ct);
    }
    private (string Token, string Cookie)? _csrfPair;
    private (string Token, string Cookie) FetchCsrf()
    {
        using var response = Client.GetAsync("/admin/auth/csrf", Ct).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(response.Content.ReadAsStream(Ct)).RootElement.GetProperty("token").GetString()!;
        return (token, response.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
    }
    public async Task<string> Seed()
    {
        using var scope = Host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AdminSessionStore>().CreateAsync(new()
        { AccessToken = "synthetic-old-access-marker", IdToken = "synthetic-old-id-marker", Issuer = SignaCoreAuthorityStub.Issuer, Subject = "old-sub", DisplayName = "old-user", Roles = ["admin"], AccessTokenExpiresAt = Clock.Now.AddMinutes(15) }, Ct);
    }
    /// <summary>The session-cookie value a signed-in browser would hold for a stored handle.</summary>
    public string Cookie(string handle) => AdminSessionTestCookie.For(Host.Services, handle);
    public int TokenPosts => Authority.TokenPosts;
    public Dictionary<string, string> TokenForm => Authority.TokenForm;
    public string LastAccess => Authority.LastAccess;
    public string LastId => Authority.LastId;
    public void AssertSafeLogs(Transaction t)
    {
        // The correlation cookie's random name suffix and the nonce cookie's protected
        // value are the handshake secrets a log line must never carry.
        var correlationSecret = t.Cookies[0][".AspNetCore.Correlation.".Length..].Split('=')[0];
        var nonceSecret = t.Cookies.Length > 1 ? t.Cookies[1].Split('=')[1] : "";
        foreach (var marker in new[] { SignaCoreAuthorityStub.Code, SignaCoreAuthorityStub.Secret, LastAccess, LastId, Authority.TokenForm.GetValueOrDefault("code_verifier", ""), correlationSecret, nonceSecret, "sensitive-description-marker", "sensitive-code-marker", "sensitive-unknown-error-marker", "synthetic-old-access-marker", "synthetic-old-id-marker", "?state=" })
            if (marker.Length > 1) Assert.DoesNotContain(Logs.Messages, line => line.Contains(marker, StringComparison.Ordinal));
    }
    public void Dispose() { Client?.Dispose(); Host.Dispose(); Base.Dispose(); Authority.Dispose(); }
}
internal sealed class Clock : TimeProvider { public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }
internal sealed class Logs : ILoggerProvider
{
    public ConcurrentBag<string> Messages { get; } = [];
    public ILogger CreateLogger(string categoryName) => new Recorder(categoryName, Messages);
    public void Dispose() { }
    private sealed class Recorder(string category, ConcurrentBag<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull { messages.Add(category + " scope: " + Render(state)); return null; }
        private static string Render<T>(T state) => state is IEnumerable<KeyValuePair<string, object?>> pairs
            ? string.Join("; ", pairs.Select(pair => pair.Key + "=" + pair.Value)) : state?.ToString() ?? "";
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => messages.Add(category + ": " + formatter(state, exception) + " structured: " + Render(state) + " exception: " + exception);
    }
}
