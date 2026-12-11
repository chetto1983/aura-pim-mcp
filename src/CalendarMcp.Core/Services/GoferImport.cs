using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using CalendarMcp.Core.Changes;
using CalendarMcp.Core.Configuration;
using CalendarMcp.Core.Models;
using CalendarMcp.Core.Providers;
using CalendarMcp.Core.Security;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CalendarMcp.Core.Services;

/// <summary>
/// Moves every account this server holds into Gofer, which replaces it (Aura's Gofer plan 2, Task 4). Gofer's import
/// ledger answers a pair it has seen with "already-imported" and changes nothing, so the push runs at start and then
/// every hour, which carries the accounts connected here since. It dies with this server: it reads the files the
/// providers read and adds nothing they use. Later changes here (a new token, a new password) do not follow.
/// </summary>
public sealed class GoferImport : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromHours(1);

    private const string SecretHeader = "X-Gofer-Admin-Secret";

    private readonly IOptionsMonitor<CalendarMcpConfiguration> _options;
    private readonly PasswordProtector _protector;
    private readonly ILogger<GoferImport> _logger;
    private readonly HttpClient _http;

    public GoferImport(
        IOptionsMonitor<CalendarMcpConfiguration> options, PasswordProtector protector, ILogger<GoferImport> logger)
        : this(options, protector, logger, new SocketsHttpHandler())
    {
    }

    // A client of its own, not one from IHttpClientFactory: the factory's handlers log each request, and these
    // carry refresh tokens and passwords.
    internal GoferImport(
        IOptionsMonitor<CalendarMcpConfiguration> options, PasswordProtector protector, ILogger<GoferImport> logger,
        HttpMessageHandler handler)
    {
        _options = options;
        _protector = protector;
        _logger = logger;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(1) };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Target(_options.CurrentValue.GoferImport) is null)
            return;

        using var timer = new PeriodicTimer(Every);
        do
        {
            await RunOnceAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// Pushes each account once and logs one line for it: the tenant, Gofer's provider name and Gofer's HTTP status,
    /// or why nothing was sent. Never a token, a password, an address or a response body.
    /// </summary>
    internal async Task RunOnceAsync(CancellationToken ct)
    {
        var settings = _options.CurrentValue;
        if (Target(settings.GoferImport) is not { } target)
            return;

        foreach (var account in settings.Accounts)
        {
            var provider = GoferProvider(account.Provider);
            string status;
            try
            {
                status = provider is null ? "not-mail" : await PushAsync(target, account, provider, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                status = "unreachable";
            }
            catch (Exception)
            {
                // The exception is not logged: a parse error can quote the file it read.
                status = "unreadable";
            }

            _logger.LogInformation(
                "gofer-import tenant={Tenant} provider={Provider} status={Status}",
                account.TenantId, provider ?? account.Provider, status);
        }
    }

    private sealed record GoferTarget(string ImportsBase, string Secret);

    private static GoferTarget? Target(GoferImportConfiguration import) =>
        string.IsNullOrWhiteSpace(import.Url) || string.IsNullOrWhiteSpace(import.Secret)
            ? null
            : new GoferTarget(import.Url.TrimEnd('/') + "/instance/users/", import.Secret);

    /// <summary>Gofer's name for the provider, or null for an account with no mail (a calendar feed).</summary>
    private static string? GoferProvider(string provider) => ChangesProviders.Family(provider) switch
    {
        ChangesProviders.Google => "gmail",
        ChangesProviders.Microsoft365 => "microsoft365",
        ChangesProviders.Outlook => "outlook.com",
        ChangesProviders.Imap => "imap",
        _ => null
    };

    private async Task<string> PushAsync(GoferTarget target, AccountInfo account, string provider, CancellationToken ct)
    {
        var body = provider switch
        {
            "gmail" => OAuthBody(account, provider, GoogleRefreshToken(account.Id), email: ""),
            "imap" => ImapBody(account),
            _ => MicrosoftBody(account, provider)
        };
        if (body is null)
            return "not-linked";

        using var request = new HttpRequestMessage(
            HttpMethod.Post, target.ImportsBase + Uri.EscapeDataString(account.TenantId) + "/imports")
        {
            Content = JsonContent.Create(body, body.GetType())
        };
        request.Headers.Add(SecretHeader, target.Secret);
        using var response = await _http.SendAsync(request, ct);
        return ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
    }

    private static object? OAuthBody(AccountInfo account, string provider, string? refreshToken, string email) =>
        string.IsNullOrEmpty(refreshToken)
            ? null
            : new
            {
                source_id = account.Id,
                provider,
                email,
                display_name = account.DisplayName,
                oauth = new { refresh_token = refreshToken }
            };

    /// <summary>The refresh token in the file Google's FileDataStore wrote for the account, a serialized TokenResponse.</summary>
    private static string? GoogleRefreshToken(string accountId)
    {
        var path = ConfigurationPaths.GetGoogleTokenFilePath(accountId);
        if (!File.Exists(path))
            return null;

        using var token = JsonDocument.Parse(File.ReadAllText(path));
        return StringProperty(token.RootElement, "refresh_token");
    }

    /// <summary>
    /// The refresh token MSAL cached for the account's own client. On Linux the cache is MSAL's v3 JSON in a plain file
    /// (see M365AuthenticationService): a "RefreshToken" map whose entries carry client_id, home_account_id and secret,
    /// and an "Account" map whose entries carry home_account_id and username.
    /// </summary>
    private static object? MicrosoftBody(AccountInfo account, string provider)
    {
        var path = ConfigurationPaths.GetMsalCachePath(account.Id);
        if (!account.ProviderConfig.TryGetValue("clientId", out var clientId) || !File.Exists(path))
            return null;

        using var cache = JsonDocument.Parse(File.ReadAllText(path));
        var refresh = Entries(cache.RootElement, "RefreshToken")
            .FirstOrDefault(entry => StringProperty(entry, "client_id") == clientId);
        if (refresh.ValueKind != JsonValueKind.Object)
            return null;

        var home = StringProperty(refresh, "home_account_id");
        var user = Entries(cache.RootElement, "Account")
            .FirstOrDefault(entry => home is not null && StringProperty(entry, "home_account_id") == home);
        var email = user.ValueKind == JsonValueKind.Object ? StringProperty(user, "username") ?? "" : "";
        return OAuthBody(account, provider, StringProperty(refresh, "secret"), email);
    }

    /// <summary>
    /// The account's IMAP and SMTP settings as the provider reads them. An account stored without a TLS mode keeps
    /// MailKit's Auto: TLS from the first byte on the implicit-TLS ports, STARTTLS on the others.
    /// </summary>
    private object? ImapBody(AccountInfo account)
    {
        var cfg = ImapProviderService.ImapAccountConfig.From(account.Id, account.ProviderConfig, _protector);
        // Gofer needs the address, and this server keeps it only as the username of most mailboxes.
        if (!cfg.Username.Contains('@'))
            return null;

        return new
        {
            source_id = account.Id,
            provider = "imap",
            email = cfg.Username,
            display_name = account.DisplayName,
            imap = new
            {
                imap_host = cfg.ImapHost,
                imap_port = cfg.ImapPort,
                imap_tls = TlsMode(cfg.ImapSecurity, cfg.ImapPort),
                smtp_host = cfg.SmtpHost,
                smtp_port = cfg.SmtpPort,
                smtp_tls = TlsMode(cfg.SmtpSecurity, cfg.SmtpPort),
                username = cfg.Username,
                password = cfg.Password
            }
        };
    }

    private static string TlsMode(string? security, int port) => security?.ToLowerInvariant() switch
    {
        "ssl" => "tls",
        "starttls" => "starttls",
        "none" => "plaintext",
        _ => port is 993 or 465 ? "tls" : "starttls"
    };

    private static IEnumerable<JsonElement> Entries(JsonElement root, string section) =>
        root.TryGetProperty(section, out var map) && map.ValueKind == JsonValueKind.Object
            ? map.EnumerateObject().Select(entry => entry.Value)
            : [];

    private static string? StringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
