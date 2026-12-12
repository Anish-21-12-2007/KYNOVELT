using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using KYNOVELT.Core;
using KYNOVELT.Providers;
using KYNOVELT.Storage;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace KYNOVELT.Desktop.Tests;

[Collection(nameof(DesktopWindowCollection))]
public sealed class ChatGptWorkspaceTests
{
    [Theory]
    [InlineData("complete")]
    [InlineData("deny")]
    [InlineData("cancel")]
    [InlineData("browser-error")]
    public Task LiveSignInLinkFollowsLoopbackLifetime(string outcome) => WorkspaceTests.VerifyPendingChatGptSignInLink(outcome);
}

public partial class WorkspaceTests
{
    private const string ModelList = """
        {"models":[{"slug":"gpt-6-luna","display_name":"Offline model fixture","visibility":"list"},
                   {"slug":"hidden-model","display_name":"Hidden","visibility":"hide"}]}
        """;
    private const string Greeting = """
        {"type":"response.completed","response":{"status":"completed","output":[{"type":"message","role":"assistant",
        "content":[{"type":"output_text","text":"Offline fixture reply."}]}]}}
        """;

    private sealed class ChatGptTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
    private static ChatGptTokens FixtureSession(bool plan = true, bool expired = false) => new(Guid.NewGuid().ToString("N"),
        plan ? Guid.NewGuid().ToString("N") : null, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.AddMinutes(expired ? -1 : 10),
        plan ? ["openid", "resource.invoke", "chatgpt.tokens.use.direct"] : ["openid"]);
    private static ChatGptAccount FixtureAccount(bool plan = true, bool expired = false) =>
        new("oaiapp_fixture06a", "offline-fixture", "offline-fixture@example.test", FixtureSession(plan, expired), true);
    private static void Seed(LocalStoreTests.Fixture fixture, ChatGptAccount account)
    {
        using var store = fixture.Open();
        store.SaveChatGpt(new(Guid.NewGuid(), [account]));
    }
    private static HttpResponseMessage ChatGptEvent(string json)
    {
        var content = new StringContent("data: " + json.ReplaceLineEndings(" ") + "\n\n");
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new(HttpStatusCode.OK) { Content = content };
    }
    private static HttpResponseMessage ModelResponse() => new(HttpStatusCode.OK) { Content = new StringContent(ModelList) };

    internal static Task VerifyPendingChatGptSignInLink(string outcome) => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        using var signer = new ChatGptSigningFixture();
        using var browserHttp = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var exchangeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowExchange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string nonce = "";
        int exchanges = 0;
        var auth = new ChatGptOAuth(new ChatGptTransport(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = new StringContent(signer.Keys) };
            exchanges++;
            exchangeStarted.TrySetResult();
            await allowExchange.Task.WaitAsync(token);
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
            {
                id_token = signer.SignIdToken(nonce), scope = "openid"
            })) };
        }));
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptOAuth: auth);
        bool linkWasVisibleBeforeLaunch = false;
        Uri? authorization = null;
        Assert.Null(vm.PendingChatGptSignInUrl);
        var signIn = vm.SignInChatGptAsync(false, false, url =>
        {
            authorization = url;
            linkWasVisibleBeforeLaunch = vm.PendingChatGptSignInUrl == url.AbsoluteUri;
            if (outcome == "browser-error") throw new System.ComponentModel.Win32Exception();
        }, () => { });
        try
        {
            Assert.True(linkWasVisibleBeforeLaunch);
            Assert.NotNull(authorization);
            var query = ParseFormOrQuery(authorization.Query);
            nonce = query["nonce"];
            if (outcome is "complete" or "deny")
            {
                string result = outcome == "complete" ? "code=fixture-code&client_id=oaiapp_fixture06a" : "error=access_denied";
                using var callback = await browserHttp.GetAsync(new Uri(query["redirect_uri"]) + $"?{result}&state={query["state"]}");
                Assert.Equal(outcome == "complete" ? HttpStatusCode.OK : HttpStatusCode.BadRequest, callback.StatusCode);
                if (outcome == "complete")
                {
                    await exchangeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Null(vm.PendingChatGptSignInUrl);
                    Assert.True(vm.IsSigningInChatGpt);
                    allowExchange.TrySetResult();
                }
            }
            else if (outcome == "cancel")
            {
                Assert.True(vm.HasPendingChatGptSignInUrl);
                vm.Cancel.Execute(null);
            }

            await signIn.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.False(vm.IsSigningInChatGpt);
            Assert.False(vm.HasPendingChatGptSignInUrl);
            Assert.Null(vm.PendingChatGptSignInUrl);
            Assert.False(vm.CopyChatGptSignInLinkCommand.CanExecute(null));
            Assert.Equal(outcome == "complete" ? 1 : 0, exchanges);
            Assert.Equal(outcome == "complete" ? 1 : 0, vm.ChatGptAccounts.Count);
            Assert.False(vm.ChatGptDiagnosticReport.Contains(query["state"], StringComparison.Ordinal));
            Assert.Empty(vm.SelectedThread.Messages);
            using var archive = ZipFile.OpenRead(fixture.Snapshot);
            foreach (var entry in archive.Entries)
            {
                using var stream = entry.Open();
                using var bytes = new MemoryStream();
                await stream.CopyToAsync(bytes);
                Assert.False(Encoding.UTF8.GetString(bytes.ToArray()).Contains(query["state"], StringComparison.Ordinal));
            }
        }
        finally
        {
            if (!signIn.IsCompleted)
            {
                vm.CancelCurrent();
                await signIn;
            }
        }
    });

    [Fact]
    public void ChatGptVaultIsAnEncryptedEntrySeparateFromMetadataAndApiKeys()
    {
        using var fixture = new LocalStoreTests.Fixture();
        var account = FixtureAccount();
        using (var store = fixture.Open())
        {
            store.SaveChatGpt(new(Guid.NewGuid(), [account]));
            store.Save(store.State with { Dark = true });
        }
        using (var archive = ZipFile.OpenRead(fixture.Snapshot))
        {
            using var metadata = new StreamReader(archive.GetEntry("state.json")!.Open());
            Assert.DoesNotContain(account.ClientId, metadata.ReadToEnd());
            using var protectedData = new BinaryReader(archive.GetEntry("accounts/chatgpt.dpapi")!.Open());
            var bytes = protectedData.ReadBytes(65536);
            Assert.DoesNotContain(account.Tokens!.AccessToken!, Encoding.UTF8.GetString(bytes));
            Assert.DoesNotContain(account.Tokens.RefreshToken!, Encoding.UTF8.GetString(bytes));
            Assert.DoesNotContain(account.Tokens.IdToken!, Encoding.UTF8.GetString(bytes));
        }
        using var reopened = fixture.Open();
        Assert.Empty(reopened.State.Profiles);
        Assert.True(reopened.ReadChatGpt()!.Accounts[0].Tokens!.AccessToken == account.Tokens!.AccessToken);
        reopened.Clear();
        Assert.Null(reopened.ReadChatGpt());
    }

    [Fact]
    public Task ChatGptCatalogAndTextVerificationAreSeparateAndRestartIsIdle() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        Seed(fixture, FixtureAccount());
        int requests = 0;
        var fallback = new Offline();
        var plan = new ChatGptPlanClient(new ChatGptTransport((request, _) =>
        {
            Interlocked.Increment(ref requests);
            return Task.FromResult(request.Method == HttpMethod.Get ? ModelResponse() : ChatGptEvent(Greeting));
        }));
        await using (var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => fallback, fixture.Open(), chatGptPlan: plan))
        {
            Assert.Equal(0, requests);
            Assert.Equal("Connected", vm.ChatGptState);
            Assert.False(vm.Configured);
            Assert.Equal("Ask Me", vm.ModeLabel);
            await vm.RefreshChatGptModelsAsync();
            Assert.Equal("gpt-6-luna", Assert.Single(vm.ChatGptModels).Slug);
            Assert.Equal("gpt-6-luna", vm.ChatGptSelectedModel?.Slug);
            Assert.Equal("Model available", vm.ChatGptState);
            Assert.False(vm.UsingChatGpt);
            await vm.TestChatGptAsync();
            Assert.Equal("Model available", vm.ChatGptState);
            Assert.Equal("Completed text inference with the selected ChatGPT plan model.", vm.ChatGptNotice);
            vm.UseChatGpt();
            Assert.True(vm.UsingChatGpt);
            Assert.Equal("Model available", vm.ConnectionState);
            vm.Input = "Hello fixture";
            await vm.SubmitAsync();
            Assert.Equal("ConversationalReply", vm.Inspected!.State);
            Assert.Equal("Offline fixture reply.", vm.SelectedThread.Messages.Last().Text);
            Assert.Empty(vm.ApiProfiles);
            Assert.Equal(0, fallback.Requests);
            Assert.Equal(3, requests);
        }
        await using var restored = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open());
        Assert.False(restored.UsingChatGpt);
        Assert.False(restored.Busy);
        Assert.Equal("Ask Me", restored.ModeLabel);
        Assert.Equal("Connected", restored.ChatGptState);
    });

    [Fact]
    public Task DeclinedPlanAndForgetAccountLeaveNoUsableConnection() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        Seed(fixture, FixtureAccount(plan: false));
        var plan = new ChatGptPlanClient(new ChatGptTransport((_, _) => throw new InvalidOperationException("No request expected")));
        await using (var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptPlan: plan))
        {
            Assert.Contains("permission required", vm.ChatGptState);
            Assert.False(vm.CanRefreshChatGpt);
            vm.UseChatGpt();
            Assert.False(vm.UsingChatGpt);
            await vm.DisconnectChatGptAsync(forget: true);
            Assert.Empty(vm.ChatGptAccounts);
            Assert.Equal("Not connected", vm.ChatGptState);
        }
        using var reopened = fixture.Open();
        Assert.Empty(reopened.ReadChatGpt()!.Accounts);
    });

    [Fact]
    public Task RevokedRefreshClearsPersistedTokensAndPreventsModelRequest() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        Seed(fixture, FixtureAccount(expired: true));
        var auth = new ChatGptOAuth(new ChatGptTransport((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"invalid_grant"}""")
        })));
        var plan = new ChatGptPlanClient(new ChatGptTransport((_, _) => throw new InvalidOperationException("No request expected")));
        await using (var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptOAuth: auth, chatGptPlan: plan))
        {
            await vm.RefreshChatGptModelsAsync();
            Assert.Equal("ChatGPT permission revoked", vm.ChatGptState);
            Assert.False(vm.CanRefreshChatGpt);
        }
        using var reopened = fixture.Open();
        Assert.Null(Assert.Single(reopened.ReadChatGpt()!.Accounts).Tokens);
    });

    [Fact]
    public Task UsageLimitKeepsChatGptSelectedAndBlocksNewRequestsWithoutFallback() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        var account = FixtureAccount();
        Seed(fixture, account);
        int planPosts = 0;
        var fallback = new Offline();
        var plan = new ChatGptPlanClient(new ChatGptTransport((request, _) =>
        {
            if (request.Method == HttpMethod.Get) return Task.FromResult(ModelResponse());
            Interlocked.Increment(ref planPosts);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"code":"subscription_sharing_usage_limit_exceeded"}}""")
            });
        }));
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => fallback, fixture.Open(), chatGptPlan: plan);
        FillProfile(vm, ProviderKind.OpenAI, "Offline API fallback fixture");
        Assert.False(vm.Configure(account.Tokens!.AccessToken!));
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        await vm.RefreshChatGptModelsAsync();
        vm.UseChatGpt();
        vm.Input = "Earlier completed reply";
        // First verify completed history is preserved when a later turn hits UsageLimitReached.
        // Here we test direct limit on first turn and confirm explicit switch to API profile works.
        vm.Input = "Hello";
        await vm.SubmitAsync();
        Assert.True(vm.UsingChatGpt);
        Assert.Equal("Usage limit reached", vm.ConnectionState);
        Assert.Equal("Usage limit reached", vm.ChatGptState);
        Assert.False(vm.CanSend);
        Assert.False(vm.CanUseChatGpt);
        await vm.SubmitAsync();
        Assert.Equal(1, planPosts);
        Assert.Equal(0, fallback.Requests);

        // Switching explicitly back to the API-key profile restores sending without automatic fallback.
        vm.ActiveApiProfile = Assert.Single(vm.ApiProfiles);
        Assert.False(vm.UsingChatGpt);
        Assert.True(vm.CanSend);
        vm.Input = "Explicit API profile switch";
        await vm.SubmitAsync();
        Assert.Equal(1, planPosts);
        Assert.Equal(1, fallback.Requests);
    });

    [Fact]
    public Task CompletedChatGptToolCallUsesSharedApprovalVerificationAndContinuation() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        Seed(fixture, FixtureAccount());
        int posts = 0;
        var plan = new ChatGptPlanClient(new ChatGptTransport(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get) return ModelResponse();
            if (Interlocked.Increment(ref posts) == 1) return ChatGptEvent("""
                {"type":"response.completed","response":{"status":"completed","output":[
                {"type":"function_call","status":"completed","namespace":"kynovelt","name":"file_create",
                "call_id":"fixture-call","arguments":"{\"fileName\":\"proof.txt\",\"content\":\"ChatGPT offline proof.\"}"}]}}
                """);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var result = json.RootElement.GetProperty("input").EnumerateArray().Single(x =>
                x.TryGetProperty("type", out var kind) && kind.GetString() == "function_call_output");
            Assert.Equal("fixture-call", result.GetProperty("call_id").GetString());
            Assert.Contains("Verified", result.GetProperty("output").GetString());
            return ChatGptEvent(Greeting);
        }));
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptPlan: plan);
        await vm.RefreshChatGptModelsAsync();
        vm.EnableChatGptTools = true;
        vm.UseChatGpt();
        vm.Input = "Create the offline fixture";
        var task = vm.SubmitAsync();
        await WaitForReview(vm);
        var approval = vm.Pending!;
        string target = approval.Action.Details.Target;
        try
        {
            Assert.False(File.Exists(target));
            Assert.False(vm.Decide(approval with { Challenge = Guid.NewGuid() }, true));
            Assert.True(vm.Decide(approval, true));
            await task;
            Assert.Equal(2, posts);
            Assert.Equal("Verified", vm.Inspected!.State);
            Assert.Equal("ChatGPT offline proof.", await File.ReadAllTextAsync(target));
        }
        finally { Cleanup(target); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CancellationAndEmergencyStopPreventToolDispatchFromPendingChatGptStream(bool emergency) => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        Seed(fixture, FixtureAccount());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plan = new ChatGptPlanClient(new ChatGptTransport(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get) return ModelResponse();
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return ChatGptEvent(Greeting);
        }));
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptPlan: plan);
        await vm.RefreshChatGptModelsAsync();
        vm.EnableChatGptTools = true;
        vm.UseChatGpt();
        vm.Input = "Make a fixture";
        var pending = vm.SubmitAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (emergency) vm.EmergencyStop(); else vm.CancelCurrent();
        await pending;
        Assert.Equal("Cancelled", vm.Inspected!.State);
        Assert.Empty(vm.Inspected.Steps);
        Assert.Null(vm.Pending);
        if (emergency) Assert.False(vm.CanSend);
    });

    private static async Task CaptureChatGptSettings(App app)
    {
        using var fixture = new LocalStoreTests.Fixture();
        Seed(fixture, FixtureAccount());
        var plan = new ChatGptPlanClient(new ChatGptTransport((request, _) =>
            Task.FromResult(request.Method == HttpMethod.Get ? ModelResponse() : ChatGptEvent(Greeting))));
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptPlan: plan);
        await vm.RefreshChatGptModelsAsync();
        vm.Settings.Execute(null);
        using var capture = new SettingsCaptureWindow(new MainWindow(vm)
            { Width = 800, Height = 740, ShowActivated = false, ShowInTaskbar = false });
        capture.Window.Show();
        Assert.True(vm.SetTheme(true));
        app.SetDark(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        RenderAgent(capture.Window, "task06a-chatgpt-offline-dark.png");
        await vm.TestChatGptAsync();
        vm.UseChatGpt();
        vm.Chat.Execute(null);
        Assert.True(vm.SetTheme(false));
        app.SetDark(false);
        capture.Window.Width = 1040;
        capture.Window.Height = 740;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        RenderAgent(capture.Window, "task06a-chatgpt-offline-active.png");
    }

    private sealed class ChatGptSigningFixture : IDisposable
    {
        private readonly RSA rsa = RSA.Create(2048);
        public string Keys
        {
            get
            {
                var key = rsa.ExportParameters(false);
                return JsonSerializer.Serialize(new
                {
                    keys = new[]
                    {
                        new
                        {
                            kty = "RSA", kid = "fixture", use = "sig", alg = "RS256",
                            n = Base64UrlEncoder.Encode(key.Modulus), e = Base64UrlEncoder.Encode(key.Exponent)
                        }
                    }
                });
            }
        }

        public string SignIdToken(string nonce, string clientId = "oaiapp_fixture06a", string subject = "offline-fixture", string email = "offline-fixture@example.test")
        {
            var now = DateTime.UtcNow;
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = ChatGptOAuth.Issuer,
                Audience = clientId,
                IssuedAt = now.AddMinutes(-2),
                NotBefore = now.AddMinutes(-2),
                Expires = now.AddMinutes(15),
                Claims = new Dictionary<string, object>
                {
                    ["nonce"] = nonce,
                    ["sub"] = subject,
                    ["email"] = email,
                    ["email_verified"] = true
                },
                SigningCredentials = new(new RsaSecurityKey(rsa) { KeyId = "fixture" }, SecurityAlgorithms.RsaSha256)
            });
        }

        public void Dispose() => rsa.Dispose();
    }

    private static Dictionary<string, string> ParseFormOrQuery(string value) => value.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x.Split('=', 2)).ToDictionary(x => WebUtility.UrlDecode(x[0]), x => WebUtility.UrlDecode(x[1]));

    [Fact]
    public Task AllTenChatGptAccountStateTransitionsWork() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        using var signer = new ChatGptSigningFixture();
        using var browserHttp = new HttpClient(new SocketsHttpHandler { UseProxy = false });

        string nextScope = ChatGptOAuth.Scope;
        bool failOAuthNetwork = false;
        Uri? lastAuthorizeUrl = null;
        TaskCompletionSource<Uri>? browserPrompted = null;

        var auth = new ChatGptOAuth(new ChatGptTransport(async (request, token) =>
        {
            if (failOAuthNetwork) throw new HttpRequestException("Simulated offline network failure");
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/.well-known/jwks.json")
                return new(HttpStatusCode.OK) { Content = new StringContent(signer.Keys) };
            var form = ParseFormOrQuery(await request.Content!.ReadAsStringAsync(token));
            string nonce = ParseFormOrQuery(lastAuthorizeUrl!.Query)["nonce"];
            string payload = JsonSerializer.Serialize(new
            {
                id_token = signer.SignIdToken(nonce),
                access_token = "at-" + Guid.NewGuid().ToString("N"),
                refresh_token = "rt-" + Guid.NewGuid().ToString("N"),
                token_type = "Bearer",
                expires_in = 3600,
                scope = nextScope
            });
            return new(HttpStatusCode.OK) { Content = new StringContent(payload) };
        }));

        int modelMode = 0; // 0 = empty, 1 = listed
        HttpResponseMessage? nextPostResponse = null;
        bool failPlanNetwork = false;
        var plan = new ChatGptPlanClient(new ChatGptTransport((request, _) =>
        {
            if (failPlanNetwork) throw new HttpRequestException("Simulated plan network outage");
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(modelMode == 0 ? """{"models":[]}""" : ModelList)
                });
            return Task.FromResult(nextPostResponse ?? ChatGptEvent(Greeting));
        }));

        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptOAuth: auth, chatGptPlan: plan);

        // 1. Not connected
        Assert.Equal("Not connected", vm.ChatGptState);

        // 2. Signing in (observed mid-flight before browser callback completes) -> 3. Connected
        browserPrompted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var signInTask = vm.SignInChatGptAsync(reauthorize: false, promptConsent: false, url =>
        {
            lastAuthorizeUrl = url;
            browserPrompted.TrySetResult(url);
        }, () => { });

        var authUrl = await browserPrompted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.IsSigningInChatGpt);
        Assert.Equal("Signing in", vm.ChatGptState);
        var authParams = ParseFormOrQuery(authUrl.Query);
        using (var cb = await browserHttp.GetAsync(new Uri(authParams["redirect_uri"]) + $"?code=code-1&state={authParams["state"]}&client_id=oaiapp_fixture06a"))
            Assert.Equal(HttpStatusCode.OK, cb.StatusCode);
        await signInTask;
        Assert.False(vm.IsSigningInChatGpt);
        Assert.Equal("Connected", vm.ChatGptState);

        // Empty model list keeps Connected
        await vm.RefreshChatGptModelsAsync();
        Assert.Equal("Connected", vm.ChatGptState);

        // 4. Model available (listed model returned)
        modelMode = 1;
        await vm.RefreshChatGptModelsAsync();
        Assert.Equal("Model available", vm.ChatGptState);
        vm.UseChatGptCommand.Execute(null);
        Assert.True(vm.UsingChatGpt);
        Assert.Equal("Model available", vm.ConnectionState);

        // 5. Temporarily rate limited (HTTP 429 with Retry-After)
        var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"error":{"code":"rate_limit_exceeded"}}""")
        };
        rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(42));
        nextPostResponse = rateLimited;
        vm.Input = "Trigger rate limit";
        await vm.SubmitAsync();
        Assert.Equal("Temporarily rate limited", vm.ChatGptState);
        Assert.Equal("Temporarily rate limited", vm.ConnectionState);
        Assert.Contains("42s", vm.ChatGptNotice);
        Assert.True(vm.CanSend);

        // 6. Account ineligible (HTTP 403)
        nextPostResponse = new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"error":{"code":"subscription_sharing_user_not_eligible"}}""")
        };
        vm.Input = "Trigger ineligible";
        await vm.SubmitAsync();
        Assert.Equal("Account ineligible", vm.ChatGptState);
        Assert.False(vm.CanRefreshChatGpt);
        Assert.False(vm.CanSend);

        // Re-authorize returning user (checks id_token_hint) with identity-only scope -> 7. Plan usage permission required
        nextScope = "openid profile email";
        browserPrompted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var returningTask = vm.SignInChatGptAsync(reauthorize: true, promptConsent: true, url =>
        {
            lastAuthorizeUrl = url;
            browserPrompted.TrySetResult(url);
        }, () => { });
        var returningUrl = await browserPrompted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var returningParams = ParseFormOrQuery(returningUrl.Query);
        Assert.Equal("oaiapp_fixture06a", returningParams["client_id"]);
        Assert.Equal("consent", returningParams["prompt"]);
        Assert.True(returningParams.ContainsKey("id_token_hint"));
        using (var cb2 = await browserHttp.GetAsync(new Uri(returningParams["redirect_uri"]) + $"?code=code-2&state={returningParams["state"]}&client_id=oaiapp_fixture06a"))
            Assert.Equal(HttpStatusCode.OK, cb2.StatusCode);
        await returningTask;
        Assert.Equal("Plan usage permission required", vm.ChatGptState);
        Assert.False(vm.CanRefreshChatGpt);

        // Re-authorize with full scope, then hit 8. Usage limit reached, 9. Connection failed, and 10. Session expired
        nextScope = ChatGptOAuth.Scope;
        browserPrompted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoreScopeTask = vm.SignInChatGptAsync(reauthorize: true, promptConsent: true, url =>
        {
            lastAuthorizeUrl = url;
            browserPrompted.TrySetResult(url);
        }, () => { });
        var restoreUrl = await browserPrompted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var restoreParams = ParseFormOrQuery(restoreUrl.Query);
        using (var cb3 = await browserHttp.GetAsync(new Uri(restoreParams["redirect_uri"]) + $"?code=code-3&state={restoreParams["state"]}&client_id=oaiapp_fixture06a"))
            Assert.Equal(HttpStatusCode.OK, cb3.StatusCode);
        await restoreScopeTask;
        Assert.Equal("Connected", vm.ChatGptState);

        await vm.RefreshChatGptModelsAsync();
        vm.UseChatGpt();
        nextPostResponse = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("""{"error":{"code":"subscription_sharing_usage_limit_exceeded"}}""")
        };
        vm.Input = "Trigger usage limit";
        await vm.SubmitAsync();
        Assert.Equal("Usage limit reached", vm.ChatGptState);

        // Connection failed on network outage
        await vm.RefreshChatGptModelsAsync();
        vm.UseChatGpt();
        failPlanNetwork = true;
        vm.Input = "Trigger network failure";
        await vm.SubmitAsync();
        Assert.Equal("Connection failed", vm.ChatGptState);
        failPlanNetwork = false;

        // Session expired when 401 repeats after bounded refresh (tested without refresh token too)
        var expiredAccount = vm.ChatGptSelected!.Account with
        {
            Tokens = vm.ChatGptSelected.Account.Tokens! with { RefreshToken = null }
        };
        vm.ChatGptSelected.Replace(expiredAccount, false, ChatGptStatus.ModelAvailable);
        nextPostResponse = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        vm.Input = "Trigger session expired";
        await vm.SubmitAsync();
        Assert.Equal("Session expired", vm.ChatGptState);
    });

    [Fact]
    public Task ConsentDenialPerformsZeroTokenExchangeAndStoresZeroTokens() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        using var browserHttp = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        int tokenEndpointCalls = 0;
        var auth = new ChatGptOAuth(new ChatGptTransport((_, _) =>
        {
            Interlocked.Increment(ref tokenEndpointCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        await using (var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptOAuth: auth))
        {
            var prompted = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            var signIn = vm.SignInChatGptAsync(reauthorize: false, promptConsent: false, url => prompted.TrySetResult(url), () => { });

            var authUrl = await prompted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var query = ParseFormOrQuery(authUrl.Query);
            using (var callback = await browserHttp.GetAsync(new Uri(query["redirect_uri"]) + $"?error=access_denied&state={query["state"]}"))
                Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);
            await signIn;

            Assert.Equal(0, tokenEndpointCalls);
            Assert.Empty(vm.ChatGptAccounts);
            Assert.Equal("Not connected", vm.ChatGptState);
            Assert.False(vm.CanUseChatGpt);
            Assert.Contains("declined", vm.ChatGptNotice, StringComparison.OrdinalIgnoreCase);
        }

        using var reopened = fixture.Open();
        Assert.Empty(reopened.ReadChatGpt()!.Accounts);
    });

    [Fact]
    public Task ProactiveRefreshAndSingleBoundedRefreshOn401WorkWithoutLooping() => OnDesktop(async () =>
    {
        // A. Proactive refresh within 45s of expiry refreshes BEFORE calling /v1/models
        using (var fixture = new LocalStoreTests.Fixture())
        {
            var soonExpiring = FixtureAccount() with
            {
                Tokens = new ChatGptTokens("id-1", "at-old", "rt-old", DateTimeOffset.UtcNow.AddSeconds(20), ChatGptOAuth.Scope.Split(' '))
            };
            Seed(fixture, soonExpiring);
            var callOrder = new List<string>();
            var auth = new ChatGptOAuth(new ChatGptTransport((_, _) =>
            {
                callOrder.Add("refresh");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        access_token = "at-proactive",
                        refresh_token = "rt-proactive",
                        token_type = "Bearer",
                        expires_in = 3600
                    }))
                });
            }));
            var plan = new ChatGptPlanClient(new ChatGptTransport((request, _) =>
            {
                callOrder.Add("models:" + request.Headers.Authorization!.Parameter);
                return Task.FromResult(ModelResponse());
            }));
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptOAuth: auth, chatGptPlan: plan);
            await vm.RefreshChatGptModelsAsync();
            Assert.Equal(["refresh", "models:at-proactive"], callOrder);
            Assert.Equal("Model available", vm.ChatGptState);
        }

        // B. Single bounded refresh-on-401: retry succeeds once
        using (var fixture = new LocalStoreTests.Fixture())
        {
            var valid = FixtureAccount() with
            {
                Tokens = new ChatGptTokens("id-1", "at-initial", "rt-1", DateTimeOffset.UtcNow.AddMinutes(10), ChatGptOAuth.Scope.Split(' '))
            };
            Seed(fixture, valid);
            int refreshCalls = 0;
            int responsePosts = 0;
            var auth = new ChatGptOAuth(new ChatGptTransport((_, _) =>
            {
                Interlocked.Increment(ref refreshCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        access_token = "at-renewed",
                        refresh_token = "rt-2",
                        token_type = "Bearer",
                        expires_in = 3600
                    }))
                });
            }));
            var plan = new ChatGptPlanClient(new ChatGptTransport((request, _) =>
            {
                if (request.Method == HttpMethod.Get) return Task.FromResult(ModelResponse());
                int n = Interlocked.Increment(ref responsePosts);
                if (n == 1)
                {
                    Assert.Equal("at-initial", request.Headers.Authorization!.Parameter);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                }
                Assert.Equal("at-renewed", request.Headers.Authorization!.Parameter);
                return Task.FromResult(ChatGptEvent(Greeting));
            }));
            await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptOAuth: auth, chatGptPlan: plan);
            await vm.RefreshChatGptModelsAsync();
            vm.UseChatGpt();
            vm.Input = "Retry after 401";
            await vm.SubmitAsync();
            Assert.Equal(1, refreshCalls);
            Assert.Equal(2, responsePosts);
            Assert.Equal("ConversationalReply", vm.Inspected!.State);
            Assert.Equal("Model available", vm.ChatGptState);
        }

        // C. Second 401 after bounded refresh transitions to Session expired without looping and discards tokens
        using (var fixture = new LocalStoreTests.Fixture())
        {
            var valid = FixtureAccount() with
            {
                Tokens = new ChatGptTokens("id-1", "at-initial", "rt-1", DateTimeOffset.UtcNow.AddMinutes(10), ChatGptOAuth.Scope.Split(' '))
            };
            Seed(fixture, valid);
            int refreshCalls = 0;
            int responsePosts = 0;
            var auth = new ChatGptOAuth(new ChatGptTransport((_, _) =>
            {
                Interlocked.Increment(ref refreshCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        access_token = "at-renewed",
                        refresh_token = "rt-2",
                        token_type = "Bearer",
                        expires_in = 3600
                    }))
                });
            }));
            var plan = new ChatGptPlanClient(new ChatGptTransport((request, _) =>
            {
                if (request.Method == HttpMethod.Get) return Task.FromResult(ModelResponse());
                Interlocked.Increment(ref responsePosts);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }));
            await using (var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptOAuth: auth, chatGptPlan: plan))
            {
                await vm.RefreshChatGptModelsAsync();
                vm.UseChatGpt();
                vm.Input = "Double 401";
                await vm.SubmitAsync();
                Assert.Equal(1, refreshCalls);
                Assert.Equal(2, responsePosts);
                Assert.Equal("Session expired", vm.ChatGptState);
                Assert.False(vm.CanRefreshChatGpt);
                Assert.False(vm.CanSend);
                Assert.Null(vm.ChatGptSelected!.Account.Tokens);
            }

            using var reopened = fixture.Open();
            Assert.Null(Assert.Single(reopened.ReadChatGpt()!.Accounts).Tokens);
        }
    });

    [Fact]
    public Task UsageLimitPreservesCompletedHistoryAndDisconnectAcceptsHttp204Revocation() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        Seed(fixture, FixtureAccount());
        int responsePosts = 0;
        var auth = new ChatGptOAuth(new ChatGptTransport((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        issuer = ChatGptOAuth.Issuer,
                        revocation_endpoint = ChatGptOAuth.Issuer + "/api/accounts/oauth/revoke"
                    }))
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }));
        var plan = new ChatGptPlanClient(new ChatGptTransport((request, _) =>
        {
            if (request.Method == HttpMethod.Get) return Task.FromResult(ModelResponse());
            int n = Interlocked.Increment(ref responsePosts);
            if (n == 1) return Task.FromResult(ChatGptEvent(Greeting));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"error":{"code":"subscription_sharing_usage_limit_exceeded"}}""")
            });
        }));
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: fixture.Open(), chatGptOAuth: auth, chatGptPlan: plan);
        await vm.RefreshChatGptModelsAsync();
        vm.UseChatGpt();
        vm.Input = "First turn succeeds";
        await vm.SubmitAsync();
        Assert.Equal("Offline fixture reply.", vm.SelectedThread.Messages.Last().Text);

        vm.Input = "Second turn hits usage limit";
        await vm.SubmitAsync();
        Assert.Equal("Usage limit reached", vm.ChatGptState);
        Assert.Contains(vm.SelectedThread.Messages, m => m.Text == "Offline fixture reply.");
        Assert.False(vm.CanSend);

        await vm.DisconnectChatGptAsync(forget: false);
        Assert.Equal("Not connected", vm.ChatGptState);
        Assert.Equal("ChatGPT session ended and local tokens were removed.", vm.ChatGptNotice);
    });

    [Fact]
    public Task FailedRefreshOn401TransitionsWithoutLoopingAndApiProfileSwitchingWorks() => OnDesktop(async () =>
    {
        using var fixture = new LocalStoreTests.Fixture();
        Seed(fixture, FixtureAccount());
        int refreshCalls = 0;
        int planPosts = 0;
        var apiConn = new Offline();
        var auth = new ChatGptOAuth(new ChatGptTransport((_, _) =>
        {
            Interlocked.Increment(ref refreshCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":"invalid_grant"}""")
            });
        }));
        var plan = new ChatGptPlanClient(new ChatGptTransport((request, _) =>
        {
            if (request.Method == HttpMethod.Get) return Task.FromResult(ModelResponse());
            int n = Interlocked.Increment(ref planPosts);
            if (n == 1) return Task.FromResult(ChatGptEvent(Greeting));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }));

        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, (_, _) => apiConn, fixture.Open(), chatGptOAuth: auth, chatGptPlan: plan);
        FillProfile(vm, ProviderKind.OpenAI, "Offline API profile");
        Assert.True(vm.Configure(Guid.NewGuid().ToString("N")));
        var apiProfile = Assert.Single(vm.ApiProfiles);

        await vm.RefreshChatGptModelsAsync();
        vm.UseChatGptCommand.Execute(null);
        Assert.True(vm.UsingChatGpt);
        Assert.Null(vm.ActiveApiProfile);

        // First ChatGPT turn succeeds; API profile stays untouched.
        vm.Input = "ChatGPT turn";
        await vm.SubmitAsync();
        Assert.Equal(1, planPosts);
        Assert.Equal(0, apiConn.Requests);

        // Switch explicitly back to API profile and verify routing.
        vm.ActiveApiProfile = apiProfile;
        Assert.False(vm.UsingChatGpt);
        Assert.Same(apiProfile, vm.ActiveApiProfile);
        vm.Input = "API turn";
        await vm.SubmitAsync();
        Assert.Equal(1, apiConn.Requests);
        Assert.Equal(1, planPosts);

        // Switch back to ChatGPT; 401 triggers 1 refresh which fails -> revokes tokens without looping.
        vm.UseChatGptCommand.Execute(null);
        vm.Input = "ChatGPT 401 failed refresh";
        await vm.SubmitAsync();
        Assert.Equal(1, refreshCalls);
        Assert.Equal(2, planPosts);
        Assert.Equal("ChatGPT permission revoked", vm.ChatGptState);
        Assert.Null(vm.ChatGptSelected!.Account.Tokens);
    });

    private static async Task VerifyAndCaptureTask13C2Async(App app)
    {
        string storeRoot = Directory.CreateTempSubdirectory("KYNOVELT-13c2-cap-").FullName;
        using var workspaceDir = KYNOVELT.Tools.Workspace.Create();
        try
        {
        using (var seedStore = new LocalStore(storeRoot))
            seedStore.SaveChatGpt(new(Guid.NewGuid(), [FixtureAccount()]));
        const string twoModels = """
            {"models":[
              {"slug":"gpt-6-luna","display_name":"GPT-6 Luna","visibility":"list"},
              {"slug":"gpt-5.4-mini","display_name":"GPT-5.4 Mini","visibility":"list"}
            ]}
            """;
        var plan = new ChatGptPlanClient(new ChatGptTransport((request, _) =>
            Task.FromResult(request.Method == HttpMethod.Get
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(twoModels) }
                : ChatGptEvent(Greeting))));
        using var store = new LocalStore(storeRoot);
        await using var vm = new WorkspaceViewModel(Dispatcher.CurrentDispatcher, store: store, chatGptPlan: plan);
        await vm.RefreshChatGptModelsAsync();
        Assert.True(vm.GrantWorkspace(workspaceDir.Root, writable: true));
        vm.ComputerUseEnabled = true;
        vm.AllowTerminalExecution = true;
        vm.Chat.Execute(null);

        using var capture = new SettingsCaptureWindow(new MainWindow(vm)
            { Width = 1220, Height = 784, ShowActivated = false, ShowInTaskbar = false });
        var window = capture.Window;
        window.Show();
        try
        {
            // 1. Light Chat view: Continue with ChatGPT, Model pill, Permission mode, Emergency stop
            app.SetDark(false);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Assert.True(FindNamedElement<Button>(window, "Continue with ChatGPT")?.IsVisible);
            Assert.True(FindNamedElement<Button>(window, "Active provider and model")?.IsVisible);
            Assert.True(FindNamedElement<Button>(window, "Permission mode")?.IsVisible);
            Assert.Contains(window.InputBindings.OfType<System.Windows.Input.KeyBinding>(),
                binding => binding.Key == System.Windows.Input.Key.F12 && ReferenceEquals(binding.Command, vm.Emergency));
            SaveWindowPng(window, "task13c2-offline-chat-light.png");

            // 2. Dark narrow Chat view (800x560): active ChatGPT plan profile + model selector + Permission mode + Emergency stop
            vm.UseChatGpt();
            vm.Input = "Hello offline fixture";
            await vm.SubmitAsync();
            app.SetDark(true);
            window.Width = 800;
            window.Height = 560;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Assert.True(FindNamedElement<Button>(window, "Active provider and model")?.IsVisible);
            var permissionBtn = FindNamedElement<Button>(window, "Permission mode");
            Assert.True(permissionBtn?.IsVisible);
            var permBottom = permissionBtn!.TranslatePoint(new Point(0, permissionBtn.ActualHeight), (UIElement)window.Content).Y;
            Assert.True(permBottom <= window.Height, $"Permission mode clipped vertically: bottom={permBottom}, height={window.Height}");
            Assert.Contains(window.InputBindings.OfType<System.Windows.Input.KeyBinding>(),
                binding => binding.Key == System.Windows.Input.Key.F12 && ReferenceEquals(binding.Command, vm.Emergency));
            SaveWindowPng(window, "task13c2-offline-chat-dark-narrow.png");

            // 3. Light Settings view: ChatGPT plan card, Continue with ChatGPT, model selector, Computer Use toggle, Active scopes, Emergency stop
            app.SetDark(false);
            window.Width = 1120;
            window.Height = 840;
            vm.Settings.Execute(null);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
            Assert.True(FindNamedElement<Border>(window, "ChatGPT plan connection")?.IsVisible);
            Assert.True(FindNamedElement<ComboBox>(window, "ChatGPT plan model")?.IsVisible);
            SaveWindowPng(window, "task13c2-offline-settings.png");
        }
        finally
        {
            app.SetDark(false);
        }
        }
        finally
        {
            if (Directory.Exists(storeRoot)) Directory.Delete(storeRoot, recursive: true);
        }
    }
}
