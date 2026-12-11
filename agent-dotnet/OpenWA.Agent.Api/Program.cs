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
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAgentInfrastructure(builder.Configuration);
builder.Services.AddHostedService<TriageWorker>();

var app = builder.Build();

app.MapGet("/", () => Results.Ok(new { status = "ok", model = builder.Configuration["Agent:ModelId"] }));

var unsignedWarned = false;

app.MapPost("/webhook", async (HttpRequest request, IAgentOrchestrator orchestrator, TriageService triage, AuditLog audit,
    IOptions<AgentOptions> options, ILogger<Program> logger) =>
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
    
    // Triage workflow: store, acknowledge and summarise for the owner instead of replying directly
    if (triage.IsEnabled)
    {
        _ = Task.Run(async () => {
            try {
                await triage.HandleIncomingAsync(session, payload!);
            } catch (Exception ex) {
                logger.LogError(ex, "Error in triage workflow");
            }
        });
        return Results.Ok(new { status = "triage" });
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
