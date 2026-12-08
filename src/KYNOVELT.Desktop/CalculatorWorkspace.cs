using System.Globalization;
using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed class CalculatorTool(CalculatorWindows target, GraphicalWorker worker) : ITool
{
    private sealed record Calculation(CalculatorObservation State, string[] Buttons, int Expected, string Expression);
    internal static readonly ToolSchema Definition = new("ui.calculate", "ui_calculate",
        "Perform one integer addition, subtraction, multiplication or exact division in the authorized Windows Calculator. Replaces its current entry.",
        """{"type":"object","properties":{"left":{"type":"integer","minimum":0,"maximum":99},"operation":{"type":"string","enum":["add","subtract","multiply","divide"]},"right":{"type":"integer","minimum":0,"maximum":99}},"required":["left","operation","right"],"additionalProperties":false}""");

    public ToolSchema Schema => Definition;
    public Risk Risk => Risk.Sensitive;

    public ActionDetails Validate(string arguments) => Validate(arguments, default);

    public ActionDetails Validate(string arguments, CancellationToken token)
    {
        var (left, operation, right) = Parse(arguments);
        var (button, symbol, expected) = operation switch
        {
            "add" => ("plusButton", "+", left + right),
            "subtract" => ("minusButton", "−", left - right),
            "multiply" => ("multiplyButton", "×", left * right),
            "divide" => ("divideButton", "÷", left / right),
            _ => throw new RejectedRequest("Unsupported Calculator operation.")
        };

        if (target.IsDisposed) throw new RejectedRequest("Calculator authorization was revoked.");
        CalculatorObservation state;
        try { state = worker.RunAsync(target.Observe, token).GetAwaiter().GetResult(); }
        catch (TimeoutException) { throw new RejectedRequest("Calculator inspection timed out before review."); }
        catch (ObjectDisposedException) { throw new RejectedRequest("Calculator authorization was revoked before review."); }
        catch (InvalidOperationException) when (target.IsDisposed) { throw new RejectedRequest("Calculator authorization was revoked before review."); }
        string expression = FormattableString.Invariant($"{left}{symbol}{right}=").Replace('−', '-');
        var calculation = new Calculation(state, ["clearButton", .. Digits(left), button, .. Digits(right), "equalButton"], expected, expression);
        var preview = $"Replace the current entry with {left} {symbol} {right}. Expected result {expected}.\n{target.DisplayIdentity}\nScope {target.Scope}";
        return new ActionDetails(target.Scope, "Windows Calculator display", JsonSerializer.Serialize(calculation), preview);
    }

    internal static (int Left, string Operation, int Right) Parse(string arguments)
    {
        if (arguments.Length > 256) throw new RejectedRequest("Calculator arguments exceed the size limit.");
        try
        {
            using var document = JsonDocument.Parse(arguments, FileCreationSchema.JsonOptions);
            var keys = document.RootElement;
            if (keys.ValueKind != JsonValueKind.Object || keys.EnumerateObject().Count() != 3 ||
                !keys.TryGetProperty("left", out var left) || left.ValueKind != JsonValueKind.Number || !left.TryGetInt32(out int a) || a is < 0 or > 99 ||
                !keys.TryGetProperty("right", out var right) || right.ValueKind != JsonValueKind.Number || !right.TryGetInt32(out int b) || b is < 0 or > 99 ||
                !keys.TryGetProperty("operation", out var operation) || operation.ValueKind != JsonValueKind.String ||
                operation.GetString() is not ("add" or "subtract" or "multiply" or "divide"))
                throw new RejectedRequest("Use add, subtract, multiply or divide with two integers from 0 to 99.");
            if (operation.GetString() == "divide" && (b == 0 || a % b != 0))
                throw new RejectedRequest("Division requires a nonzero divisor and an exact integer result.");
            return (a, operation.GetString()!, b);
        }
        catch (JsonException) { throw new RejectedRequest("Calculator arguments must be an exact JSON object."); }
    }

    private static IEnumerable<string> Digits(int value) => value.ToString(CultureInfo.InvariantCulture).Select(digit => $"num{digit}Button");

    public async Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        if (target.IsDisposed || details.ResourceScope != target.Scope)
            return new(ExecutionStatus.Rejected, "Calculator authorization changed.", Failure: FailureKind.ScopeOrPermission);
        var calculation = JsonSerializer.Deserialize<Calculation>(details.Payload)!;
        int attempted = 0;
        try
        {
            int result = await worker.RunAsync(ct => target.Calculate(calculation.State, calculation.Buttons, calculation.Expected, calculation.Expression,
                () => Volatile.Write(ref attempted, 1), ct), context.Cancellation).ConfigureAwait(false);
            string message = $"Calculator displayed {result}.";
            return new(ExecutionStatus.Verified, message,
                new CalculatorEvidence(details.Target, target.ProcessId, result), ModelData: result.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception error) when (error is RejectedRequest or OperationCanceledException or TimeoutException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            if (Volatile.Read(ref attempted) != 0)
                return new(ExecutionStatus.Unverified, "Calculator may have changed. Inspect its display before retrying.", Failure: FailureKind.Verification);
            if (error is OperationCanceledException && context.Cancellation.IsCancellationRequested)
                return new(ExecutionStatus.Cancelled, "Calculator cancelled before input.", Failure: FailureKind.Cancelled);
            if (target.IsDisposed || error is ObjectDisposedException)
                return new(ExecutionStatus.Rejected, "Calculator authorization was revoked before input.", Failure: FailureKind.ScopeOrPermission);
            return error switch
            {
                RejectedRequest => new(ExecutionStatus.Rejected, error.Message, Failure: FailureKind.Validation),
                OperationCanceledException => new(ExecutionStatus.Cancelled, "Calculator cancelled before input.", Failure: FailureKind.Cancelled),
                _ => new(ExecutionStatus.ExecutionFailed, "Calculator could not be accessed before input.", Failure: FailureKind.Execution)
            };
        }
    }
}

internal sealed record CalculatorEvidence(string Target, int ProcessId, int Result)
    : VerificationEvidence("Independent Calculator UI Automation display read-back", Target);

internal sealed partial class WorkspaceViewModel
{
    private CalculatorWindows? calculator;
    private bool calculatorAuthorized, calculatorIntent, activeGraphicalWork, dedicatedGraphicalWork;
    private string calculatorStatus = "Calculator access is off.";

    public string CalculatorStatus => calculatorStatus;
    public string? CalculatorIdentity => calculator?.DisplayIdentity;
    public bool CalculatorIntent => calculatorIntent;
    public bool CanInspectCalculator => Editable && !paused && !stopped && ForegroundGraphics && graphicalTarget == null;
    public bool CanAuthorizeCalculator => CanInspectCalculator && calculator != null && !calculatorAuthorized;
    public bool CanStartCalculator => ComputerUseEnabled && CanInspectCalculator && calculatorAuthorized && profile?.Connection is IAgentProvider && profile.Config.Capabilities.NativeFunctions;
    public bool CanRevokeCalculator => calculator != null;
    private bool ForegroundGraphics => PresentationState == WindowPresentationState.Foreground && !sessionGraphicalRestricted;

    internal Task DiscoverCalculatorAsync()
    {
        ui.VerifyAccess();
        if (!CanInspectCalculator) return Task.CompletedTask;
        RevokeCalculatorAccess();
        return operation = RunCalculatorOperationAsync("Inspecting Calculator", async token =>
        {
            var found = await graphicalWorker.RunAsync(CalculatorWindows.Discover, token);
            try
            {
                await graphicalWorker.RunAsync(found.Observe, token);
                token.ThrowIfCancellationRequested();
                calculator = found;
                calculatorStatus = "Calculator detected. Review its identity before authorizing arithmetic.";
            }
            finally { if (calculator != found) found.Dispose(); }
        });
    }

    internal Task AuthorizeCalculatorAsync()
    {
        ui.VerifyAccess();
        if (!CanAuthorizeCalculator) return Task.CompletedTask;
        var target = calculator!;
        return operation = RunCalculatorOperationAsync("Authorizing Calculator", async token =>
        {
            await graphicalWorker.RunAsync(target.Observe, token);
            token.ThrowIfCancellationRequested();
            calculatorAuthorized = true;
            EnableComputerUsePreference();
            calculatorStatus = "Calculator authorized for this session. Arithmetic replaces the current entry.";
        });
    }

    internal void BeginCalculatorObjective()
    {
        ui.VerifyAccess();
        if (!CanStartCalculator) return;
        calculatorIntent = true;
        graphicalIntent = visionIntent = false;
        Navigate("Conversation");
    }

    internal void RevokeCalculatorAccess()
    {
        ui.VerifyAccess();
        if (calculator == null) return;
        if (dedicatedGraphicalWork) CancelCurrent();
        calculator.Dispose();
        calculator = null;
        calculatorAuthorized = calculatorIntent = false;
        calculatorStatus = "Calculator access is off.";
        Refresh();
    }

    private async Task RunCalculatorOperationAsync(string label, Func<CancellationToken, Task> action)
    {
        activeGraphicalWork = true;
        dedicatedGraphicalWork = true;
        Begin(label);
        try { await action(cancel!.Token); }
        catch (OperationCanceledException) { calculatorStatus = "Calculator operation cancelled."; }
        catch (RejectedRequest ex) { calculatorStatus = ex.Message; }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception or
            System.IO.IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        { calculatorStatus = "Windows could not inspect the supported Calculator window."; }
        finally { activeGraphicalWork = false; dedicatedGraphicalWork = false; End(); }
    }
}
