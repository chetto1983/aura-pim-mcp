using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using CalendarMcp.Core.Configuration;
using CalendarMcp.Core.Models;
using CalendarMcp.Core.Security;
using CalendarMcp.Core.Services;
using CalendarMcp.Tests.Helpers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;

namespace CalendarMcp.Tests.Services;

/// <summary>
/// The push that moves this server's accounts into Gofer. It carries refresh tokens and passwords, so what it logs
/// is checked as closely as what it sends.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class GoferImportTests
{
    private const string GoferUrl = "http://aura-gofer:8090/MailClient";
    private const string Secret = "gofer-secret-sentinel";
    private const string GoogleToken = "google-refresh-sentinel";
    private const string MicrosoftToken = "microsoft-refresh-sentinel";
    private const string ImapPassword = "imap-password-sentinel";
    private const string Address = "sentinel.person@example.com";
    private const string MicrosoftClient = "11111111-2222-3333-4444-555555555555";

    private readonly PasswordProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly RecordingLogs _logs = new();
    private readonly List<(HttpRequestMessage Request, string Body)> _posts = [];
    private string _directory = null!;
    private string? _previousConfig;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "calendar-mcp-gofer-import", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _previousConfig = Environment.GetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable);
        Environment.SetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable, _directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable, _previousConfig);
        Directory.Delete(_directory, recursive: true);
    }

    [TestMethod]
    public async Task GoferImportPushesEachAccountOnce()
    {
        var accounts = LinkedAccounts();
        var gofer = Gofer(HttpStatusCode.Created);

        await Import(accounts, gofer).RunOnceAsync(CancellationToken.None);

        Assert.HasCount(3, _posts);
        foreach (var (account, (request, body)) in accounts.Zip(_posts))
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual($"{GoferUrl}/instance/users/{account.TenantId}/imports", request.RequestUri!.AbsoluteUri);
            Assert.AreEqual(Secret, request.Headers.GetValues("X-Gofer-Admin-Secret").Single());
            using var json = JsonDocument.Parse(body);
            Assert.AreEqual(account.Id, json.RootElement.GetProperty("source_id").GetString());
        }

        using var google = JsonDocument.Parse(_posts[0].Body);
        Assert.AreEqual("gmail", google.RootElement.GetProperty("provider").GetString());
        Assert.AreEqual(GoogleToken, google.RootElement.GetProperty("oauth").GetProperty("refresh_token").GetString());

        using var imap = JsonDocument.Parse(_posts[1].Body);
        var server = imap.RootElement.GetProperty("imap");
        Assert.AreEqual(Address, imap.RootElement.GetProperty("email").GetString());
        Assert.AreEqual(ImapPassword, server.GetProperty("password").GetString());
        Assert.AreEqual("tls", server.GetProperty("imap_tls").GetString());
        Assert.AreEqual(993, server.GetProperty("imap_port").GetInt32());
        Assert.AreEqual("starttls", server.GetProperty("smtp_tls").GetString());

        using var microsoft = JsonDocument.Parse(_posts[2].Body);
        Assert.AreEqual("microsoft365", microsoft.RootElement.GetProperty("provider").GetString());
        Assert.AreEqual(MicrosoftToken, microsoft.RootElement.GetProperty("oauth").GetProperty("refresh_token").GetString());
        Assert.AreEqual(Address, microsoft.RootElement.GetProperty("email").GetString());
    }

    [TestMethod]
    public async Task GoferImportNeverLogsSecrets()
    {
        var accounts = LinkedAccounts();
        // A token file that does not parse: the error must not reach the log with the file's text in it.
        var broken = TestData.CreateAccount(id: "tenant__broken", provider: "google");
        WriteFile(ConfigurationPaths.GetGoogleTokenFilePath(broken.Id), "{\"refresh_token\": \"" + GoogleToken);
        accounts.Add(broken);
        // An answer that echoes the request must not be logged either.
        var gofer = new FakeHttp().On(_ => true, request =>
        {
            _posts.Add((request, request.Content!.ReadAsStringAsync().Result));
            return FakeHttp.Json(_posts[^1].Body, HttpStatusCode.BadGateway);
        });

        await Import(accounts, gofer).RunOnceAsync(CancellationToken.None);

        Assert.HasCount(accounts.Count, _logs.Lines);
        var line = new Regex("^gofer-import tenant=[0-9a-f-]{36} provider=[a-z.0-9]+ status=[a-z0-9-]+$");
        foreach (var logged in _logs.Lines)
        {
            Assert.IsTrue(line.IsMatch(logged), logged);
            foreach (var sentinel in new[] { Secret, GoogleToken, MicrosoftToken, ImapPassword, Address, "sentinel" })
                Assert.DoesNotContain(sentinel, logged);
        }
        CollectionAssert.AreEqual(
            new[] { "status=502", "status=502", "status=502", "status=unreadable" },
            _logs.Lines.Select(logged => logged[logged.LastIndexOf("status=", StringComparison.Ordinal)..]).ToArray());
    }

    [TestMethod]
    public async Task GoferImportOffWithoutConfig()
    {
        var gofer = Gofer(HttpStatusCode.Created);
        foreach (var (url, secret) in new[] { (GoferUrl, ""), ("", Secret), (" ", Secret), (GoferUrl, (string?)null) })
        {
            var import = Import(LinkedAccounts(), gofer, url, secret);

            await import.RunOnceAsync(CancellationToken.None);
            await import.StartAsync(CancellationToken.None);

            // Off means the service ends at once, without waiting for the hourly tick.
            await import.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.IsEmpty(gofer.Requests);
        Assert.IsEmpty(_logs.Lines);
    }

    private FakeHttp Gofer(HttpStatusCode status) => new FakeHttp().On(_ => true, request =>
    {
        _posts.Add((request, request.Content!.ReadAsStringAsync().Result));
        return FakeHttp.Json("{\"status\":\"imported\"}", status);
    });

    private GoferImport Import(List<AccountInfo> accounts, FakeHttp gofer, string? url = GoferUrl, string? secret = Secret)
    {
        var configuration = new CalendarMcpConfiguration
        {
            Accounts = accounts,
            GoferImport = new GoferImportConfiguration { Url = url, Secret = secret }
        };
        return new GoferImport(
            new TestOptionsMonitor<CalendarMcpConfiguration>(configuration), _protector,
            _logs.CreateLogger<GoferImport>(), gofer);
    }

    /// <summary>A Google, an IMAP and a Microsoft 365 account, each with the credential its provider reads.</summary>
    private List<AccountInfo> LinkedAccounts()
    {
        var google = TestData.CreateAccount(id: "tenant__gmail", provider: "google");
        WriteFile(ConfigurationPaths.GetGoogleTokenFilePath(google.Id),
            JsonSerializer.Serialize(new { access_token = "old-access", refresh_token = GoogleToken, token_type = "Bearer" }));

        var imap = TestData.CreateAccount(id: "tenant__imap", provider: "imap", providerConfig: new()
        {
            ["imapHost"] = "imap.example.com",
            ["imapPort"] = "993",
            ["smtpHost"] = "smtp.example.com",
            ["smtpPort"] = "587",
            ["username"] = Address,
            ["password"] = _protector.Protect(ImapPassword)
        });

        var microsoft = TestData.CreateAccount(id: "tenant__m365", provider: "microsoft365", providerConfig: new()
        {
            ["clientId"] = MicrosoftClient,
            ["tenantId"] = "organizations"
        });
        WriteFile(ConfigurationPaths.GetMsalCachePath(microsoft.Id), JsonSerializer.Serialize(new
        {
            RefreshToken = new Dictionary<string, object>
            {
                ["other"] = new { home_account_id = "home-other", client_id = "another-client", secret = "not-this-one" },
                ["ours"] = new { home_account_id = "home-1", client_id = MicrosoftClient, secret = MicrosoftToken }
            },
            Account = new Dictionary<string, object>
            {
                ["home-1"] = new { home_account_id = "home-1", username = Address }
            }
        }));

        return [google, imap, microsoft];
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>Every line logged under any category, exception text included.</summary>
    private sealed class RecordingLogs : ILoggerFactory, ILogger
    {
        public List<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + (exception is null ? "" : " " + exception));
    }
}
