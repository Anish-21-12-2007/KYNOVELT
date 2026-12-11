using System.Text.Json;
using KYNOVELT.Core;
using KYNOVELT.Tools;

namespace KYNOVELT.Desktop;

internal sealed class DesktopGlobalHotkey(Func<bool> allowed, DesktopGlobalHotkey.SendShortcut send) : ITool
{
    internal delegate void SendShortcut(ushort[] modifiers, ushort key, Action revalidate,
        Action beforeEffect, CancellationToken token);

    internal const string Scope = "desktop://windows-shortcuts";
    internal const string Name = "desktop.press_keys";
    internal static readonly ToolSchema Definition = new(Name, "desktop_press_keys",
        "In Full Access, send exactly one allowlisted Windows shortcut without a window target. Win+Alt+R toggles Game Bar recording; Win+Shift+R opens the Snipping Tool recording selector. The tool confirms only that Windows accepted the keys. Do not repeat a recording toggle to check it. Use keyboard_act for app-local keys.",
        """{"type":"object","properties":{"keys":{"type":"string","enum":["Win+Alt+R","Win+Shift+R","Win+Shift+S","Alt+Tab","Win+D"]}},"required":["keys"],"additionalProperties":false}""");

    private ActionDetails? accepted;
    private ushort[] modifiers = [];
    private ushort key;
    public ToolSchema Schema => Definition;
    public Risk Risk => Risk.Sensitive;

    public ActionDetails Validate(string arguments)
    {
        RequireAccess();
        if (arguments.Length > 128) throw new RejectedRequest("Use one supported Windows shortcut.");
        using var document = JsonDocument.Parse(arguments, new JsonDocumentOptions { MaxDepth = 2 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
            !root.TryGetProperty("keys", out var keys) || keys.ValueKind != JsonValueKind.String)
            throw new RejectedRequest("Use one supported Windows shortcut.");

        string shortcut = keys.GetString()!;
        (modifiers, key) = shortcut switch
        {
            "Win+Alt+R" => (new ushort[] { 0x5B, 0x12 }, (ushort)'R'),
            "Win+Shift+R" => (new ushort[] { 0x5B, 0x10 }, (ushort)'R'),
            "Win+Shift+S" => (new ushort[] { 0x5B, 0x10 }, (ushort)'S'),
            "Alt+Tab" => (new ushort[] { 0x12 }, (ushort)0x09),
            "Win+D" => (new ushort[] { 0x5B }, (ushort)'D'),
            _ => throw new RejectedRequest("This Windows shortcut is blocked.")
        };
        return accepted = new(Scope, shortcut, arguments, $"Send the Windows shortcut {shortcut}.");
    }

    public Task<ToolResult> ExecuteAsync(ActionDetails details, ActionExecutionContext context)
    {
        if (details != accepted) throw new RejectedRequest("The reviewed shortcut changed.");
        accepted = null;
        bool attempted = false;
        try
        {
            RequireAccess();
            send(modifiers, key, RequireAccess, () => attempted = true, context.Cancellation);
            string summary = $"Sent {details.Target}.";
            return Task.FromResult(new ToolResult(ExecutionStatus.Verified, summary,
                new UiEvidence(details.Target, "Windows accepted the complete keyboard batch", 0, Name, summary),
                ModelData: JsonSerializer.Serialize(new { shortcut = details.Target, sent = true, appEffectVerified = false })));
        }
        catch (RejectedRequest) when (attempted)
        {
            return Task.FromResult(new ToolResult(ExecutionStatus.Unverified,
                "Windows did not confirm the shortcut was sent. Check the result before trying again.",
                Failure: FailureKind.Verification));
        }
    }

    private void RequireAccess()
    {
        if (!allowed())
            throw new RejectedRequest("Windows shortcuts require Full Access on the active desktop.", FailureKind.ScopeOrPermission);
    }
}
