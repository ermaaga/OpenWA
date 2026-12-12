using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenWA.Agent.Core;
using OpenWA.Agent.Infrastructure;
using OpenWA.Agent.Infrastructure.Triage;
using OpenWA.Agent.Infrastructure.Audit;
using OpenWA.Agent.Infrastructure.Security;
using OpenWA.Agent.Infrastructure.Storage;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAgentInfrastructure(builder.Configuration);
builder.Services.AddHostedService<TriageWorker>();
builder.Services.AddHostedService<InboxWorker>();
builder.Services.AddHostedService<ClaudeWorker>();

var app = builder.Build();

app.MapGet("/", () => Results.Ok(new { status = "ok", model = builder.Configuration["Agent:ModelId"] }));

// Claude's PreToolUse hook: only a Claude started by this agent knows the token (in its environment).
app.MapPost("/claude/hook", async (HttpRequest request, OpenWA.Agent.Infrastructure.Claude.ClaudeBridge claude, CancellationToken ct) =>
{
    if (!claude.CheckToken(request.Headers["X-Bridge-Token"].ToString())) return Results.StatusCode(StatusCodes.Status403Forbidden);
    using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
    return Results.Json(await claude.HookAsync(doc.RootElement, ct));
});

// n8n → owner: a flow sends a notice or a question (token in X-N8n-Token, read by n8n from its file).
app.MapPost("/n8n/notify", async (HttpRequest request, OpenWA.Agent.Infrastructure.N8n.N8nBridge n8n, CancellationToken ct) =>
{
    if (!n8n.CheckToken(request.Headers["X-N8n-Token"].ToString())) return Results.Json(new { ok = false, error = "token mancante o sbagliato" }, statusCode: 403);
    if (request.ContentLength > 64_000) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    JsonDocument doc;
    try { doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct); }
    catch (JsonException) { return Results.Json(new { ok = false, error = "JSON non valido" }, statusCode: 400); }
    using (doc)
    {
        var (status, body) = await n8n.NotifyAsync(doc.RootElement, ct);
        return Results.Json(body, statusCode: status);
    }
});
app.Services.GetRequiredService<OpenWA.Agent.Infrastructure.N8n.N8nBridge>().EnsureToken();

var unsignedWarned = false;

app.MapPost("/webhook", async (HttpRequest request, IAgentOrchestrator orchestrator, TriageService triage, AuditLog audit,
    AgentDb db, InboxSignal inbox, IOptions<AgentOptions> options, ILogger<Program> logger) =>
{
    using var buffer = new MemoryStream();
    await request.Body.CopyToAsync(buffer);
    if (buffer.Length > 2_000_000) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    var body = buffer.ToArray();

    // Only OpenWA knows the secret: an unsigned or wrongly signed webhook is a forged message.
    var secretFile = options.Value.WebhookSecretFile;
    if (!string.IsNullOrEmpty(secretFile) && File.Exists(secretFile))
    {
        var secret = (await File.ReadAllTextAsync(secretFile)).Trim();
        var signature = request.Headers[WebhookSignature.Header].ToString();
        if (!WebhookSignature.IsValid(body, signature, secret))
        {
            logger.LogWarning("Webhook rejected: missing or wrong {Header}", WebhookSignature.Header);
            await audit.LogAsync("system", "webhook.rejected", "Webhook rifiutato: firma mancante o sbagliata",
                new { has_signature = signature.Length > 0, bytes = body.Length, user_agent = request.Headers.UserAgent.ToString() }, "denied");
            return Results.Unauthorized();
        }
    }
    else if (!unsignedWarned)
    {
        unsignedWarned = true;
        logger.LogWarning("Webhook signature NOT checked: {File} not found", secretFile);
    }

    IncomingWebhookDto? webhook;
    try
    {
        webhook = JsonSerializer.Deserialize<IncomingWebhookDto>(body, JsonSerializerOptions.Web);
    }
    catch (JsonException)
    {
        return Results.BadRequest(new { status = "error", message = "Invalid JSON" });
    }
    if (webhook is null) return Results.BadRequest(new { status = "error", message = "Empty body" });

    var eventName = webhook.Event ?? "";
    var session = webhook.Session ?? webhook.SessionId ?? "default";
    
    logger.LogInformation("Webhook Received Event: '{Event}' | Session: '{Session}'", eventName, session);
    
    if (eventName != "message" && !eventName.StartsWith("message."))
    {
         return Results.Ok(new { status = "ignored" });
    }
    
    var payload = webhook.Payload ?? webhook.Data;
    var isFromMe = payload?.FromMe == true || payload?.IsFromMe == true || payload?.Key?.FromMe == true;
    if (isFromMe || eventName.Contains("ack"))
    {
         return Results.Ok(new { status = "ignored" });
    }

    var chatId = payload?.From ?? payload?.ChatId ?? payload?.Author ?? "";
    if (string.IsNullOrEmpty(chatId))
    {
         return Results.Json(new { status = "error", message = "Missing sender_chat_id" }, statusCode: 400);
    }
    
    // Triage workflow: the message is stored in the inbox before answering OpenWA, then handled by
    // InboxWorker. If the agent restarts meanwhile, it is taken up again; an OpenWA retry is a duplicate.
    if (triage.IsEnabled)
    {
        try
        {
            var stored = db.Enqueue(session, payload!.ChatId ?? payload.From ?? chatId, payload.Id, triage.IsOwnerChat(payload.ChatId ?? payload.From ?? chatId),
                JsonSerializer.Serialize(payload, JsonSerializerOptions.Web));
            if (!stored) return Results.Ok(new { status = "duplicate" });
            inbox.Notify();
            return Results.Ok(new { status = "queued" });
        }
        catch (Exception ex)
        {
            // Not stored: answering with an error lets OpenWA retry the delivery.
            logger.LogError(ex, "Inbox: message not stored");
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    // Background execution to avoid webhook timeout
    _ = Task.Run(async () => {
        try {
            await orchestrator.ProcessMessageAsync(webhook);
        } catch (Exception ex) {
            logger.LogError(ex, "Error processing message in background");
        }
    });
    
    return Results.Ok(new { status = "success" });
});

app.Run();
