using Microsoft.Extensions.Hosting;
using OpenWA.Agent.Infrastructure.Claude;

/// <summary>Runs the owner's Claude requests in the background, one at a time.</summary>
public sealed class ClaudeWorker(ClaudeBridge bridge) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => bridge.RunAsync(stoppingToken);
}
