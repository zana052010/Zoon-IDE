using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Zoon.Core.Toolchains;

namespace Zoon.Terminal.Pty;

public sealed class PtySessionFactory(ToolchainManager? toolchainManager = null)
{
    public IPtySession CreateAndStart(
        PtyStartOptions options,
        Action<string>? onOutput = null,
        Action<int>? onExited = null)
    {
        IPtySession StartWired(IPtySession session)
        {
            if (onOutput is not null) session.OutputReceived += onOutput;
            if (onExited is not null) session.Exited += onExited;
            session.Start(options);
            return session;
        }

        if (options.ShellKind == TerminalShellKind.ZoonBuiltIn)
        {
            return StartWired(new ZoonBuiltInShellSession(toolchainManager));
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                return StartWired(new WindowsConPtySession());
            }
            catch
            {
                // Fallback gracefully to built-in Zoon Shell if ConPTY is restricted
            }
        }
        else
        {
            try
            {
                return StartWired(new PosixPtySession());
            }
            catch
            {
                // Fallback gracefully to built-in Zoon Shell if /dev/ptmx is unavailable
            }
        }

        return StartWired(new ZoonBuiltInShellSession(toolchainManager));
    }
}

public static class ZoonTerminalExtensions
{
    public static IServiceCollection AddZoonTerminal(this IServiceCollection services)
    {
        services.AddSingleton<PtySessionFactory>();
        return services;
    }
}
