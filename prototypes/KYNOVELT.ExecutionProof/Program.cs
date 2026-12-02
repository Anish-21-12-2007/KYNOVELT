using System.Text.Json;

namespace KYNOVELT.ExecutionProof;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 0 || Console.IsInputRedirected || Console.IsOutputRedirected || !OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("Run in an interactive Windows console with no application arguments.");
            return 2;
        }
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            Console.WriteLine("KYNOVELT execution proof | Ask Me | Ctrl+C to cancel");
            var settings = await ConfigureAsync(stop.Token);
            Console.WriteLine($"Provider {Terminal.Quote(settings.ProviderId)} | Model {Terminal.Quote(settings.Model)} | {settings.Protocol}");
            Console.WriteLine($"POST {settings.Destination.AbsoluteUri}");
            var key = await Terminal.ReadAsync("API key (masked)", 4096, stop.Token, masked: true);
            if (key.Length == 0 || key.Any(c => c < '!' || c > '~')) throw new ArgumentException("Invalid API key input.");
            using var credential = new SessionCredential(settings, key);
            using var provider = new ProviderConnection(settings, credential);
            var mode = await Terminal.ReadAsync("1 Instruction [default]   2 Connection test (one text request, may incur usage)", 1, stop.Token);
            if (mode == "2")
            {
                await provider.CheckConnectionAsync(stop.Token);
                Console.WriteLine("Connection verified for a text request to this model. Tool calling was not tested.");
                return 0;
            }
            if (mode is not ("" or "1")) throw new ArgumentException("Choose instruction or connection test.");
            var instruction = await Terminal.ReadAsync("Instruction to send", 4096, stop.Token);
            if (string.IsNullOrWhiteSpace(instruction)) throw new ArgumentException("An instruction is required.");
            if (instruction.Contains(key, StringComparison.Ordinal)) throw new ArgumentException("Instruction contains authentication material.");

            var result = await RunInstructionAsync(provider, settings, instruction, stop.Token);
            if (result.Status == ExecutionStatus.ConversationalReply)
            {
                Console.WriteLine($"Provider reply (no tool executed) | {Terminal.Quote(result.Message)}");
                return 0;
            }
            Console.WriteLine($"{result.Status} | {result.Message}");
            return result.Status == ExecutionStatus.Verified ? 0 : 1;
        }
        catch (ProviderFailure ex) { Console.Error.WriteLine(ex.Message); }
        catch (RejectedRequest ex) { Console.Error.WriteLine(ex.Message); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); }
        catch (OperationCanceledException) { Console.Error.WriteLine("Cancelled."); }
        catch (Exception) { Console.Error.WriteLine("Local setup or execution failed. Inspect the displayed workspace if one was created."); }
        return 2;
    }

    private static async Task<ToolResult> RunInstructionAsync(IAiProvider provider, ProviderConfiguration settings,
        string instruction, CancellationToken cancellation)
    {
        var workspace = new Lazy<Workspace>(Workspace.Create);
        try
        {
            var registry = new ToolRegistry(() => new FileCreate(workspace.Value, new FileVerifier()));
            using var engine = new ExecutionEngine(provider, registry, new AskMe(new Terminal()));
            return await engine.RunAsync(instruction, settings.Timeout, cancellation);
        }
        finally
        {
            if (workspace.IsValueCreated) workspace.Value.Dispose();
        }
    }

    private static async Task<ProviderConfiguration> ConfigureAsync(CancellationToken token)
    {
        for (int i = 0; i < ProviderPreset.Choices.Count; i++)
            Console.WriteLine($"{i + 1} {ProviderPreset.Choices[i].Label}");
        var choice = await Terminal.ReadAsync("Provider", 1, token);
        var preset = ProviderPreset.Select(choice);
        var model = await SettingAsync("Exact model identifier", preset.Model, 256, token);
        var timeout = await SettingAsync("Network timeout in seconds (1-120)", ProviderConfiguration.DefaultSeconds.ToString(), 3, token);
        if (!int.TryParse(timeout, out int seconds)) throw new ArgumentException("Invalid network timeout.");
        return ProviderConfiguration.From(preset.Name, preset.BaseUrl, model, seconds, preset.Protocol);
    }

    private static async Task<string> SettingAsync(string label, string fallback, int max, CancellationToken token)
    {
        var answer = await Terminal.ReadAsync(fallback.Length == 0 ? label : $"{label} [{fallback}]", max, token);
        return answer.Length == 0 ? fallback : answer;
    }
}

internal sealed class Terminal : IUserApproval
{
    internal static string Quote(string value) => JsonSerializer.Serialize(value);

    public async Task<PermissionDecision> ReviewAsync(ProposedFile proposal, CancellationToken cancellation)
    {
        // Discard type-ahead from earlier prompts before presenting the proposal.
        while (Console.KeyAvailable)
        {
            cancellation.ThrowIfCancellationRequested();
            Console.ReadKey(intercept: true);
        }
        Console.WriteLine("Requested tool  file.create");
        Console.WriteLine($"Workspace       {Quote(proposal.Workspace)}");
        Console.WriteLine($"Target          {Quote(proposal.Path)}");
        Console.WriteLine($"Content (JSON string)  {Quote(proposal.Content)}");
        Console.WriteLine("Ask Me requires your approval. This review expires in two minutes.");
        var answer = await ReadAsync("Type APPROVE and press Enter to create this file, or press Enter to deny", 32, cancellation);
        var decision = answer == "APPROVE" ? PermissionDecision.Approved : PermissionDecision.Denied;
        Console.WriteLine($"Permission decision  {decision}");
        return decision;
    }

    internal static async Task<string> ReadAsync(string prompt, int maxLength, CancellationToken cancellation, bool masked = false)
    {
        Console.Write($"{prompt}> ");
        var buffer = new char[maxLength];
        int length = 0;
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!Console.KeyAvailable) { await Task.Delay(35, cancellation); continue; }
                var input = Console.ReadKey(intercept: true);
                if (input.Key == ConsoleKey.Enter) { Console.WriteLine(); return new string(buffer, 0, length); }
                if (input.Key == ConsoleKey.Backspace && length > 0)
                {
                    buffer[--length] = '\0';
                    Console.Write("\b \b");
                }
                else if (!char.IsControl(input.KeyChar))
                {
                    if (length == maxLength) throw new ArgumentException("Input exceeds the configured length limit.");
                    buffer[length++] = input.KeyChar;
                    Console.Write(masked ? '*' : input.KeyChar);
                }
            }
        }
        finally { Array.Clear(buffer); }
    }
}
