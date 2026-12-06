using Fleet.Shared;

namespace Fleet.Agent.Services;

/// <summary>
/// Local console entry for one Gemini turn. It is not exposed to the agent host, transport
/// callbacks or configuration. The console path cannot open a real session before #635.
/// </summary>
internal static class AntigravityInteractiveTurn
{
    internal const string Command = "gemini-interactive";

    // An internal seam for the synthetic console/ACP test. The real command cannot supply one.
    internal sealed record OfflineSession(TextReader FromAgent, TextWriter ToAgent,
        AntigravitySubscriptionRunner.OfflineEvidence? Evidence, Func<string?> CurrentAccountGeneration,
        string WorkingDirectory, TimeProvider Clock, AntigravitySubscriptionRunner.OfflineSettings Settings);

    internal static async Task<int> RunConsoleAsync(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine($"usage: Fleet.Agent {Command}");
            return 1;
        }

        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, ev) =>
        {
            ev.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try
        {
            await RunAsync(!Console.IsInputRedirected && !Console.IsOutputRedirected,
                Console.In, Console.Write, cancellationToken: cancellation.Token);
            Console.WriteLine();
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (InvalidOperationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    internal static async Task<string> RunAsync(bool isTerminal, TextReader ownerInput, Action<string> onText,
        Func<OfflineSession>? openFixture = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!isTerminal)
            throw new InvalidOperationException("antigravity_interactive_terminal_required");

        // Deny before reading input, starting a process or touching any credentials. An OS terminal
        // is not proof of account ownership; validating a real owner/runtime remains #635 work.
        if (openFixture is null)
            throw new InvalidOperationException(AgentProviders.AntigravityUnavailable);

        var session = openFixture();
        var prompt = await ownerInput.ReadLineAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(prompt))
            throw new InvalidOperationException("antigravity_interactive_input_required");
        return await AntigravitySubscriptionRunner.RunOfflineAsync(session.FromAgent, session.ToAgent,
            session.Evidence, session.CurrentAccountGeneration, session.Clock,
            session.Settings, session.WorkingDirectory, prompt, onText, cancellationToken);
    }
}
