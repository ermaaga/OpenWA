using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenWA.Agent.Infrastructure.Audit;
using OpenWA.Agent.Infrastructure.Commands;
using Xunit;

namespace OpenWA.Agent.Tests;

public class SystemCommandParserTests
{
    private static readonly string[] Services = ["openwa", "agent", "n8n", "tailscale", "dashboard", "sshd"];

    [Theory]
    [InlineData("stato", SystemVerb.Status, null, null)]
    [InlineData("Servizi?", SystemVerb.Status, null, null)]
    [InlineData("batteria", SystemVerb.Phone, null, null)]
    [InlineData("log n8n", SystemVerb.Log, "n8n", 20)]
    [InlineData("log di whatsapp 30", SystemVerb.Log, "openwa", 30)]
    [InlineData("log openwa 500", SystemVerb.Log, "openwa", 60)]
    [InlineData("audit", SystemVerb.Audit, null, 10)]
    [InlineData("audit 99", SystemVerb.Audit, null, 30)]
    [InlineData("riavvia n8n", SystemVerb.Restart, "n8n", null)]
    [InlineData("Riavvia il bot!", SystemVerb.Restart, "agent", null)]
    [InlineData("ferma n8n", SystemVerb.Stop, "n8n", null)]
    [InlineData("avvia ssh", SystemVerb.Start, "sshd", null)]
    public void Parse_RecognisesFixedCommands(string text, SystemVerb verb, string? service, int? lines)
    {
        var cmd = SystemCommandParser.Parse(text, Services);
        Assert.NotNull(cmd);
        Assert.Equal(verb, cmd.Verb);
        Assert.Equal(service, cmd.Service);
        Assert.Equal(lines, cmd.Lines);
    }

    [Theory]
    [InlineData("riavvia il server di produzione")]
    [InlineData("riavvia pippo")]
    [InlineData("log pippo")]
    [InlineData("come stai?")]
    [InlineData("rm -rf /")]
    public void Parse_IgnoresAnythingElse(string text) => Assert.Null(SystemCommandParser.Parse(text, Services));

    [Fact]
    public void Validate_RefusesWhatTheModelInvents()
    {
        Assert.Null(SystemCommandParser.Validate("shell", "n8n", null, Services));
        Assert.Null(SystemCommandParser.Validate("restart", "database", null, Services));
        Assert.Null(SystemCommandParser.Validate("restart", null, null, Services));
        Assert.Equal(new SystemCommand(SystemVerb.Restart, "openwa"), SystemCommandParser.Validate("restart", "WhatsApp", null, Services));
        Assert.Equal(60, SystemCommandParser.Validate("log", "n8n", 10_000, Services)!.Lines);
        Assert.Equal(new SystemCommand(SystemVerb.Status), SystemCommandParser.Validate("status", "ignored", null, Services));
    }
}

/// <summary>Answers like the phone's dashboard and records the actions it receives.</summary>
public sealed class FakeDashboard : HttpMessageHandler
{
    public List<string> Actions { get; } = [];
    public string Log { get; set; } = "riga 1\ntoken=abcdef1234567890\nriga 3";

    private const string Status = """
        {"services":[
          {"name":"n8n","label":"n8n","running":true,"uptime":90000,"rss":500000000,"protect":null,"has_log":true},
          {"name":"openwa","label":"OpenWA","running":true,"uptime":7200,"protect":null,"has_log":true},
          {"name":"llm","label":"LLM","running":false,"protect":null,"has_log":true},
          {"name":"tailscale","label":"Tailscale","running":true,"protect":"confirm","has_log":true},
          {"name":"dashboard","label":"Dashboard","running":true,"protect":"self","has_log":true}],
         "phone":{"battery":75.0,"charging":false,"cpu_temp":29.0,"mem_total":5840433152,"mem_avail":1609293824,"disk_free":74795081728,"wifi_rssi":-69.0}}
        """;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.Equal("1", request.Headers.GetValues("X-Dash").Single());
        var path = request.RequestUri!.AbsolutePath;
        string body;
        if (path == "/api/status") body = Status;
        else if (path == "/api/storage" && request.Method == HttpMethod.Get) body = """
            {"disk":{"total":107000000000,"free":70000000000,"used_pct":35.6},"backups":550000000,
             "plan":{"items":[{"path":"apps/agent-dotnet.prev","size":120000000,"reason":"copia precedente dell'agent"},
                              {"path":"apps/agent-dotnet.bak-mfa","size":120000000,"reason":"copia precedente dell'agent"}],"total":240000000}}
            """;
        else if (path == "/api/storage/cleanup")
        {
            Actions.Add(path);
            body = """{"freed":240000000,"deleted":["a","b"],"errors":[],"disk":{"free":70240000000}}""";
        }
        else if (path.EndsWith("/log")) body = System.Text.Json.JsonSerializer.Serialize(new { log = Log });
        else if (request.Method == HttpMethod.Post)
        {
            Actions.Add(path);
            body = """{"message":"ok"}""";
        }
        else return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}

public class OwnerConsoleTests
{
    private readonly FakeDashboard _dash = new();
    private readonly ManualClock _clock = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
    private readonly List<string> _said = [];
    private readonly OwnerConsole _console;

    public OwnerConsoleTests()
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(DashboardClient.HttpClientName)).Returns(() =>
        {
            var c = new HttpClient(_dash, disposeHandler: false) { BaseAddress = new Uri("http://127.0.0.1:8000") };
            c.DefaultRequestHeaders.Add("X-Dash", "1");
            return c;
        });
        _console = new OwnerConsole(new DashboardClient(factory.Object), new AuditLog("", NullLogger<AuditLog>.Instance), _clock,
            NullLogger<OwnerConsole>.Instance);
    }

    private Task<bool> Send(string text) => _console.TryHandleAsync(text, m => { _said.Add(m); return Task.CompletedTask; }, CancellationToken.None);

    [Fact]
    public async Task Status_ListsServices()
    {
        Assert.True(await Send("stato"));
        Assert.Contains("4/5 attivi", _said[^1]);
        Assert.Contains("⚪ LLM · fermo", _said[^1]);
        Assert.Contains("🟢 n8n · da 1 g", _said[^1]);
    }

    [Fact]
    public async Task Phone_SaysWhenNotCharging()
    {
        await Send("telefono");
        Assert.Contains("75% (NON in carica)", _said[^1]);
    }

    [Fact]
    public async Task Log_RedactsSecrets()
    {
        await Send("log n8n 5");
        Assert.Contains("token=***", _said[^1]);
        Assert.DoesNotContain("abcdef1234567890", _said[^1]);
    }

    [Fact]
    public async Task Restart_WaitsForYes()
    {
        await Send("riavvia n8n");
        Assert.Empty(_dash.Actions);
        Assert.Contains("Rispondi «sì»", _said[^1]);
        Assert.True(await Send("sì"));
        Assert.Equal(["/api/n8n/restart"], _dash.Actions);
        Assert.Contains("✅ n8n: riavviato", _said[^1]);
    }

    [Fact]
    public async Task No_CancelsTheAction()
    {
        await Send("ferma n8n");
        Assert.True(await Send("no"));
        Assert.Empty(_dash.Actions);
        Assert.False(await Send("sì"));
    }

    [Fact]
    public async Task Confirmation_ExpiresAfterTwoMinutes()
    {
        await Send("riavvia n8n");
        _clock.Advance(OwnerConsole.ConfirmWindow + TimeSpan.FromSeconds(1));
        Assert.True(await Send("ok"));
        Assert.Empty(_dash.Actions);
        Assert.Contains("scaduta", _said[^1]);
    }

    [Fact]
    public async Task Dashboard_CannotBeStoppedFromHere()
    {
        await Send("ferma dashboard");
        Assert.Contains("non si può", _said[^1]);
        Assert.False(await Send("sì"));
        Assert.Empty(_dash.Actions);
    }

    [Fact]
    public async Task StoppingTheWhatsAppGateway_WarnsThatTheChatWillStop()
    {
        await Send("ferma whatsapp");
        Assert.Contains("non potrai più scrivermi", _said[^1]);
    }

    [Fact]
    public async Task RestartingTailscale_SaysWhatsAppKeepsWorking()
    {
        await Send("riavvia vpn");
        Assert.Contains("Vuoi riavviare Tailscale?", _said[^1]);
        Assert.Contains("WhatsApp continua a funzionare", _said[^1]);
        Assert.True(await Send("sì"));
        Assert.Equal(["/api/tailscale/restart"], _dash.Actions);
    }

    [Fact]
    public async Task AlreadyStoppedOrRunning_NeedsNoConfirmation()
    {
        await Send("avvia n8n");
        Assert.Contains("già attivo", _said[^1]);
        Assert.False(await Send("sì"));
    }

    [Fact]
    public async Task Space_ShowsFreeSpaceAndWhatCleanupWouldFree()
    {
        Assert.True(await Send("spazio"));
        Assert.Contains("Spazio libero 65,2 GB", _said[^1]);
        Assert.Contains("liberi 229 MB", _said[^1]);
    }

    [Fact]
    public async Task CleanupBackups_WaitsForYes()
    {
        Assert.True(await Send("pulisci backup"));
        Assert.Contains("2 × copia precedente dell'agent", _said[^1]);
        Assert.Empty(_dash.Actions);
        Assert.True(await Send("sì"));
        Assert.Equal(["/api/storage/cleanup"], _dash.Actions);
        Assert.Contains("Liberati 229 MB (2 elementi)", _said[^1]);
    }

    [Fact]
    public async Task YesWithoutPendingAction_IsNotHandled() => Assert.False(await Send("sì"));
}
