using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using OpenWA.Agent.Core;
using OpenWA.Agent.Infrastructure.Audit;
using OpenWA.Agent.Infrastructure.Security;
using OpenWA.Agent.Infrastructure.Triage;
using Xunit;

namespace OpenWA.Agent.Tests;

public class TotpTests
{
    // RFC 6238 appendix B, SHA1, secret "12345678901234567890"
    private static readonly byte[] RfcSecret = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59, "94287082")]
    [InlineData(1111111109, "07081804")]
    [InlineData(1234567890, "89005924")]
    [InlineData(2000000000, "69279037")]
    public void Code_MatchesRfc6238Vectors(long unix, string expected) =>
        Assert.Equal(expected, Totp.Code(RfcSecret, Totp.StepOf(DateTimeOffset.FromUnixTimeSeconds(unix)), digits: 8));

    [Fact]
    public void DecodeBase32_DecodesRfcSecret() =>
        Assert.Equal(RfcSecret, Totp.DecodeBase32("GEZDGNBV GY3TQOJQ-GEZDGNBVGY3TQOJQ===="));

    [Fact]
    public void Verify_AcceptsOneStepOfDriftOnly()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var step = Totp.StepOf(now);
        Assert.Equal(step - 1, Totp.Verify(RfcSecret, Totp.Code(RfcSecret, step - 1), now));
        Assert.Equal(step + 1, Totp.Verify(RfcSecret, Totp.Code(RfcSecret, step + 1), now));
        Assert.Null(Totp.Verify(RfcSecret, Totp.Code(RfcSecret, step - 2), now));
        Assert.Null(Totp.Verify(RfcSecret, "12345", now));
        Assert.Null(Totp.Verify(RfcSecret, "abcdef", now));
    }
}

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

public sealed class OwnerAuthServiceTests : IDisposable
{
    private const string SecretB32 = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
    private readonly string _dir = Directory.CreateTempSubdirectory("ownerauth").FullName;
    private readonly ManualClock _clock = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
    private readonly OwnerAuthSettings _settings = new() { Enabled = true, SessionHours = 4, MaxFailures = 3, LockoutMinutes = 30 };

    private string SecretFile => Path.Combine(_dir, "totp.key");

    private OwnerAuthService NewService() =>
        new(SecretFile, Path.Combine(_dir, "state.json"), _clock, NullLogger<OwnerAuthService>.Instance);

    private string CurrentCode() => Totp.Code(Totp.DecodeBase32(SecretB32), Totp.StepOf(_clock.Now));

    public OwnerAuthServiceTests() => File.WriteAllText(SecretFile, SecretB32 + "\n");

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public async Task ValidCode_OpensSessionForConfiguredHours_ThenExpiresOnce()
    {
        var auth = NewService();
        var r = await auth.AuthenticateAsync(CurrentCode(), _settings);
        Assert.Equal(AuthResult.Ok, r.Result);
        Assert.Equal(_clock.Now.AddHours(4), r.ExpiresAt);
        Assert.True((await auth.StatusAsync()).Active);
        Assert.Null(await auth.TakeExpiredSessionAsync());

        _clock.Advance(TimeSpan.FromHours(4) + TimeSpan.FromSeconds(1));
        Assert.False((await auth.StatusAsync()).Active);
        Assert.NotNull(await auth.TakeExpiredSessionAsync());
        Assert.Null(await auth.TakeExpiredSessionAsync());
    }

    [Fact]
    public async Task SameCodeTwice_IsRefusedAsReplay()
    {
        var auth = NewService();
        var code = CurrentCode();
        Assert.Equal(AuthResult.Ok, (await auth.AuthenticateAsync(code, _settings)).Result);
        Assert.Equal(AuthResult.Replayed, (await auth.AuthenticateAsync(code, _settings)).Result);
    }

    [Fact]
    public async Task TooManyWrongCodes_LockOut_EvenTheRightCode_UntilTheLockoutEnds()
    {
        var auth = NewService();
        Assert.Equal(AuthResult.WrongCode, (await auth.AuthenticateAsync("000000", _settings)).Result);
        var second = await auth.AuthenticateAsync("000001", _settings);
        Assert.Equal(1, second.FailuresLeft);
        var third = await auth.AuthenticateAsync("000002", _settings);
        Assert.Equal(AuthResult.LockedOut, third.Result);
        Assert.Equal(_clock.Now.AddMinutes(30), third.LockedUntil);

        Assert.Equal(AuthResult.LockedOut, (await auth.AuthenticateAsync(CurrentCode(), _settings)).Result);

        _clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(AuthResult.Ok, (await auth.AuthenticateAsync(CurrentCode(), _settings)).Result);
    }

    [Fact]
    public async Task Lockout_ClosesAnOpenSession()
    {
        var auth = NewService();
        await auth.AuthenticateAsync(CurrentCode(), _settings);
        for (var i = 0; i < 3; i++) await auth.AuthenticateAsync("00000" + i, _settings);
        Assert.False((await auth.StatusAsync()).Active);
    }

    [Fact]
    public async Task StateSurvivesARestart()
    {
        await NewService().AuthenticateAsync(CurrentCode(), _settings);
        Assert.True((await NewService().StatusAsync()).Active);
    }

    [Fact]
    public async Task Logout_ClosesSession_AndIsNotReportedAsExpired()
    {
        var auth = NewService();
        await auth.AuthenticateAsync(CurrentCode(), _settings);
        Assert.True(await auth.LogoutAsync());
        Assert.False((await auth.StatusAsync()).Active);
        _clock.Advance(TimeSpan.FromHours(5));
        Assert.Null(await auth.TakeExpiredSessionAsync());
    }

    [Fact]
    public async Task MissingSecret_IsNotConfigured()
    {
        File.Delete(SecretFile);
        var auth = NewService();
        Assert.False(auth.IsConfigured);
        Assert.Equal(AuthResult.NotConfigured, (await auth.AuthenticateAsync("123456", _settings)).Result);
    }
}

public sealed class OwnerGateTests : IDisposable
{
    private const string SecretB32 = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
    private readonly string _dir = Directory.CreateTempSubdirectory("ownergate").FullName;
    private readonly ManualClock _clock = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
    private readonly TriageSettings _settings = new()
    {
        Enabled = true, Owner = "391234567890", DryRun = true,
        OwnerAuth = new OwnerAuthSettings { Enabled = true, SessionHours = 4 },
    };
    private readonly OwnerGate _gate;

    public OwnerGateTests()
    {
        File.WriteAllText(Path.Combine(_dir, "totp.key"), SecretB32);
        var auth = new OwnerAuthService(Path.Combine(_dir, "totp.key"), Path.Combine(_dir, "state.json"), _clock,
            NullLogger<OwnerAuthService>.Instance);
        var audit = new AuditLog("", NullLogger<AuditLog>.Instance);
        var sender = new WhatsAppSender(Mock.Of<IHttpClientFactory>(), audit, NullLogger<WhatsAppSender>.Instance);
        _gate = new OwnerGate(auth, sender, audit, _clock, NullLogger<OwnerGate>.Instance);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private const string Chat = "391234567890@c.us";

    private async Task<GateStep> Send(string text) =>
        (await _gate.HandleAsync("bot", Chat, text, _settings, CancellationToken.None)).Step;

    /// <summary>A protected action: true if it may run now.</summary>
    private Task<bool> Protected(string text = "riavvia openwa") =>
        _gate.ElevateAsync("bot", Chat, new WebhookPayload { Body = text }, false, _settings, CancellationToken.None);

    private string Code() => Totp.Code(Totp.DecodeBase32(SecretB32), Totp.StepOf(_clock.Now));

    [Fact]
    public async Task BasicCommands_PassWithoutSession()
    {
        Assert.Equal(GateStep.Continue, await Send("#12 rispondi: arrivo"));
        Assert.Equal(GateStep.Continue, await Send("aperte"));
    }

    [Fact]
    public async Task ProtectedAction_AsksTheMagicWord_ThenResumesTheHeldRequest()
    {
        Assert.False(await Protected("riavvia openwa"));
        var r = await _gate.HandleAsync("bot", Chat, Code(), _settings, CancellationToken.None);   // just the code
        Assert.Equal(GateStep.Resume, r.Step);
        Assert.Equal("riavvia openwa", r.Held!.Payload.Body);
        Assert.True(await Protected());                       // session open now
    }

    [Fact]
    public async Task BareCode_WithoutHeldRequest_OpensTheSession()
    {
        Assert.Equal(GateStep.Handled, await Send(Code()));
        Assert.True(await Protected());
    }

    [Fact]
    public async Task HeldRequest_Expires()
    {
        await Protected();
        _clock.Advance(OwnerGate.HoldFor + TimeSpan.FromMinutes(1));
        var r = await _gate.HandleAsync("bot", Chat, Code(), _settings, CancellationToken.None);
        Assert.Null(r.Held);
    }

    [Fact]
    public async Task WrongMagicWord_KeepsTheRequestHeld()
    {
        await Protected("claude: ciao");
        Assert.Equal(GateStep.Handled, await Send("000000"));
        var r = await _gate.HandleAsync("bot", Chat, "auth " + Code(), _settings, CancellationToken.None);
        Assert.Equal("claude: ciao", r.Held!.Payload.Body);
    }

    [Fact]
    public async Task OtherMessage_DropsTheHeldRequest_SoALaterCodeDoesNotRunIt()
    {
        await Protected("riavvia grafana");
        Assert.Equal(GateStep.Continue, await Send("che tempo fa domani?"));
        var r = await _gate.HandleAsync("bot", Chat, "auth " + Code(), _settings, CancellationToken.None);
        Assert.Equal(GateStep.Handled, r.Step);
        Assert.Null(r.Held);
    }

    [Fact]
    public async Task No_CancelsTheHeldRequest()
    {
        await Protected("riavvia grafana");
        Assert.Equal(GateStep.Handled, await Send("no"));
        var r = await _gate.HandleAsync("bot", Chat, Code(), _settings, CancellationToken.None);
        Assert.Null(r.Held);                                   // the code opens the session, nothing held any more
    }

    [Fact]
    public async Task AuthMessage_OpensSession_UntilLogout()
    {
        Assert.Equal(GateStep.Handled, await Send("auth " + Code()));
        Assert.True(await Protected());
        Assert.Equal(GateStep.Handled, await Send("sessione"));
        Assert.Equal(GateStep.Handled, await Send("esci"));
        Assert.False(await Protected());
    }

    [Fact]
    public async Task SessionExpires_AfterConfiguredHours()
    {
        await Send("AUTH: " + Code());
        _clock.Advance(TimeSpan.FromHours(4) + TimeSpan.FromMinutes(1));
        Assert.False(await Protected());
    }

    [Fact]
    public async Task Disabled_LetsEverythingThrough()
    {
        _settings.OwnerAuth.Enabled = false;
        Assert.Equal(GateStep.Continue, await Send("auth 123456"));
        Assert.True(await Protected());
    }
}

public class WebhookSignatureTests
{
    // Reference computed with Python: hmac.new(b"s3cr3t", b'{"event":"message"}', hashlib.sha256)
    private const string Expected = "sha256=66af0b705c2d74b9fc7ae7decaa511199d4dc993d2f20f9782a089e96e79731a";
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("{\"event\":\"message\"}");

    [Fact]
    public void Compute_MatchesOpenWaFormat() => Assert.Equal(Expected, WebhookSignature.Compute(Body, "s3cr3t"));

    [Fact]
    public void IsValid_AcceptsOnlyTheRightSignature()
    {
        Assert.True(WebhookSignature.IsValid(Body, Expected, "s3cr3t"));
        Assert.True(WebhookSignature.IsValid(Body, Expected.ToUpperInvariant().Replace("SHA256=", "sha256="), "s3cr3t"));
        Assert.False(WebhookSignature.IsValid(Body, Expected, "other"));
        Assert.False(WebhookSignature.IsValid(Encoding.UTF8.GetBytes("{\"event\":\"x\"}"), Expected, "s3cr3t"));
        Assert.False(WebhookSignature.IsValid(Body, null, "s3cr3t"));
        Assert.False(WebhookSignature.IsValid(Body, Expected, ""));
    }
}

public sealed class AuditLogTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("audit").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    // References computed with ~/apps/audit/auditlog.py (compute_hash / redact): both sides must agree.
    [Fact]
    public void Hash_MatchesPythonAuditlog()
    {
        Assert.Equal("2123a8d58eaa2cf85c54ac5342e2e9619f121bb7abab3c8821547c7375a9698f",
            AuditLog.Hash(AuditLog.Genesis, "2026-12-11T20:40:11.677Z", "abc123", "owner", "auth.ok", "Sessione MFA aperta",
                "{\"expires_at\":\"2026-12-12T00:40:11.677Z\"}", "ok", 42));
        Assert.Equal("23a73dea4afbedda6759869f1bfcf8945fe31ca9187504d4e0c8fc5b22a113d0",
            AuditLog.Hash(AuditLog.Genesis, "2026-12-11T20:40:11.677Z", null, "watchdog", "watchdog.start", "watchdog avviato",
                null, null, null));
    }

    [Fact]
    public void Redact_MatchesPythonAuditlog() =>
        Assert.Equal("auth ****** token=*** sk-ant-*** nvapi-*** gh*_*** Bearer *** \"password\": \"***\" città è",
            AuditLog.Redact("auth 123456 token=abcdef123456 sk-ant-oat01-AAAAAAAAAAAA nvapi-BBBBBBBBBBBB ghp_CCCCCCCCCCCC " +
                            "Bearer DDDDDDDDDDDD \"password\": \"segreta99\" città è"));

    [Fact]
    public async Task Events_FormAChain_AndCannotBeChangedOrDeleted()
    {
        var path = Path.Combine(_dir, "audit.db");
        var audit = new AuditLog(path, NullLogger<AuditLog>.Instance);
        AuditLog.BeginRequest();
        await audit.LogAsync("owner", "message.in", "auth 123456");
        await audit.LogAsync("agent", "message.out", "ok", new { chat = "x" }, "sent", 12);

        await using var con = new SqliteConnection($"Data Source={path};Pooling=False");
        await con.OpenAsync();
        var prev = AuditLog.Genesis;
        string? cid = null;
        await using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT ts, cid, actor, type, summary, payload, outcome, duration_ms, prev_hash, hash FROM events ORDER BY id";
            await using var r = await cmd.ExecuteReaderAsync();
            var n = 0;
            while (await r.ReadAsync())
            {
                n++;
                Assert.Equal(prev, r.GetString(8));
                var hash = AuditLog.Hash(prev, r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetInt64(7));
                Assert.Equal(hash, r.GetString(9));
                if (n == 1) Assert.Equal("auth ******", r.GetString(4));
                Assert.NotNull(cid ??= r.GetString(1));
                Assert.Equal(cid, r.GetString(1));
                prev = hash;
            }
            Assert.Equal(2, n);
        }
        await using var upd = con.CreateCommand();
        upd.CommandText = "UPDATE events SET summary = 'x'";
        await Assert.ThrowsAsync<SqliteException>(() => upd.ExecuteNonQueryAsync());
        upd.CommandText = "DELETE FROM events";
        await Assert.ThrowsAsync<SqliteException>(() => upd.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task Disabled_WritesNothing_AndUnwritablePath_DoesNotThrow()
    {
        await new AuditLog("", NullLogger<AuditLog>.Instance).LogAsync("a", "b", "c");
        await new AuditLog("/nonexistent-dir/x/audit.db", NullLogger<AuditLog>.Instance).LogAsync("a", "b", "c");
    }
}
