using Microsoft.Extensions.DependencyInjection;
using Zoon.Compilers.CSharp;
using Zoon.Compilers.Cpp;
using Zoon.Compilers.Orchestration;
using Zoon.Compilers.Toolchains;
using Zoon.Compilers.Web;
using Zoon.Sdk.Contracts;

namespace Zoon.Compilers.DependencyInjection;

public static class ZoonCompilersExtensions
{
    public static IServiceCollection AddZoonCompilers(this IServiceCollection services)
    {
        services.AddSingleton<InProcessRoslynCompiler>();
        services.AddSingleton<CppToolchainCompiler>();
        services.AddSingleton<WebToolchainCompiler>();
        services.AddSingleton<IEmbeddedCompiler>(sp => sp.GetRequiredService<InProcessRoslynCompiler>());
        services.AddSingleton<IEmbeddedCompiler>(sp => sp.GetRequiredService<CppToolchainCompiler>());
        services.AddSingleton<IEmbeddedCompiler>(sp => sp.GetRequiredService<WebToolchainCompiler>());
        services.AddSingleton<PortableToolchainInstaller>();
        services.AddSingleton<CompilerOrchestrator>();
        return services;
    }
}
