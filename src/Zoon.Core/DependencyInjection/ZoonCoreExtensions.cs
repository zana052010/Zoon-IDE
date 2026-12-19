using Microsoft.Extensions.DependencyInjection;
using Zoon.Core.Ai;
using Zoon.Core.Ai.Agent;
using Zoon.Core.Commands;
using Zoon.Core.Documents;
using Zoon.Core.Events;
using Zoon.Core.Execution;
using Zoon.Core.Settings;
using Zoon.Core.Toolchains;
using Zoon.Core.Workspace;
using Zoon.Sdk.Contracts;

namespace Zoon.Core.DependencyInjection;

public static class ZoonCoreExtensions
{
    public static IServiceCollection AddZoonCore(this IServiceCollection services)
    {
        services.AddSingleton<IEventBus, EventBus>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<ToolchainManager>();
        services.AddSingleton<ProjectDetector>();
        services.AddSingleton<WorkspaceService>();
        services.AddSingleton<DocumentService>();
        services.AddSingleton<CommandRegistry>();
        services.AddSingleton<ProcessRunnerService>();
        services.AddSingleton<AiAgentService>();
        services.AddSingleton<IAiProvider>(sp => sp.GetRequiredService<AiAgentService>());
        services.AddSingleton<WorkspaceToolExecutor>();
        services.AddSingleton<AutonomousAgentOrchestrator>();
        return services;
    }
}
