using OpenWA.Agent.Infrastructure.Commands;
using OpenWA.Agent.Infrastructure.Audit;
using OpenWA.Agent.Infrastructure.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.SemanticKernel;
using OpenWA.Agent.Core;
using OpenWA.Agent.Infrastructure.Triage;
using Polly;

namespace OpenWA.Agent.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddAgentInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AgentOptions>(configuration.GetSection("Agent"));

        var options = configuration.GetSection("Agent").Get<AgentOptions>() ?? new AgentOptions();

        // Configure Semantic Kernel
        var kernelBuilder = Kernel.CreateBuilder();
        
        if (options.LlmProvider == "OpenAI" || options.LlmProvider == "NVIDIA")
        {
            #pragma warning disable SKEXP0070, SKEXP0010
            kernelBuilder.AddOpenAIChatCompletion(
                modelId: options.ModelId,
                apiKey: options.ApiKey,
                endpoint: new Uri(options.LlmEndpoint)
            );
            #pragma warning restore SKEXP0070, SKEXP0010
        }
        
        services.AddSingleton(kernelBuilder.Build());
        services.AddTransient<IAgentOrchestrator, SemanticKernelOrchestrator>();
        services.AddSingleton<SystemPromptProvider>();

        // Triage workflow (summaries to the owner, GitHub issues)
        services.AddSingleton(new TriageStore(options.TriageStateFile));
        services.AddSingleton<TriageSettingsProvider>();
        // Owner second factor (TOTP), audit shared with the phone's dashboard
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AuditLog>();
        services.AddSingleton<OwnerAuthService>();
        services.AddSingleton<OwnerGate>();
        // Fixed commands on the phone, through the dashboard API
        services.AddSingleton<DashboardClient>();
        services.AddSingleton<OwnerConsole>();
        services.AddHttpClient(DashboardClient.HttpClientName, client =>
        {
            client.BaseAddress = new Uri(options.DashboardUrl);
            client.DefaultRequestHeaders.Add("X-Dash", "1");
            // Read at every client: the dashboard creates the file on its first start.
            if (options.DashboardSecretFile is { Length: > 0 } f && File.Exists(f))
                client.DefaultRequestHeaders.Add("X-Dash-Internal", File.ReadAllText(f).Trim());
            client.Timeout = TimeSpan.FromSeconds(90); // restarting Tailscale waits for the old process to exit
        });
        services.AddSingleton<WhatsAppSender>();
        services.AddSingleton<OpenWA.Agent.Infrastructure.Media.MediaService>();
        // Inbox (no message lost on restart) and reminders, in agent.db
        services.AddSingleton<OpenWA.Agent.Infrastructure.Storage.AgentDb>();
        services.AddSingleton<OpenWA.Agent.Infrastructure.Storage.InboxSignal>();
        services.AddSingleton<OpenWA.Agent.Infrastructure.Reminders.ReminderService>();
        services.AddSingleton<GitHubIssues>();
        services.AddSingleton<OpenWA.Agent.Infrastructure.Claude.ProjectWorkspace>();
        services.AddSingleton<OpenWA.Agent.Infrastructure.Claude.ClaudeBridge>();
        services.AddSingleton<OpenWA.Agent.Infrastructure.N8n.N8nBridge>();
        services.AddSingleton<OpenWA.Agent.Infrastructure.Llm.LlmClient>();
        services.AddSingleton<OpenWA.Agent.Infrastructure.Assistant.IAssistantModel>(sp => sp.GetRequiredService<OpenWA.Agent.Infrastructure.Llm.LlmClient>());
        services.AddSingleton<OpenWA.Agent.Infrastructure.Assistant.OwnerAssistant>();
        services.AddSingleton<OpenWA.Agent.Infrastructure.Assistant.PendingActions>();
        services.AddSingleton<OpenWA.Agent.Infrastructure.GitHub.GitHubReader>();
        services.AddSingleton<TriageService>();
        services.AddHttpClient("GitHub", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("openwa-agent");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        // Registra un client HTTP per ogni server MCP configurato
        foreach (var server in options.McpServers)
        {
            services.AddHttpClient($"McpClient_{server.Name}", client => 
            {
                client.BaseAddress = new Uri(server.Endpoint);
                
                var apiKey = server.Token;
                if (string.IsNullOrEmpty(apiKey) && server.Name == "OpenWA" && File.Exists("/app/data/.api-key"))
                {
                    try { apiKey = File.ReadAllText("/app/data/.api-key").Trim(); } catch { }
                }
                
                if (!string.IsNullOrEmpty(apiKey))
                {
                    // L'header cambia a seconda del server? Per ora usiamo X-API-Key (o Bearer)
                    client.DefaultRequestHeaders.Add("X-API-Key", apiKey);
                }
            }).AddTransientHttpErrorPolicy(policyBuilder =>
                    policyBuilder.WaitAndRetryAsync(3, retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt))));
        }

        return services;
    }
}
