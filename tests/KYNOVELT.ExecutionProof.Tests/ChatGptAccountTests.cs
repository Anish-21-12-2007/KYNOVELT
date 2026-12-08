using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace KYNOVELT.Tests;

public sealed class ChatGptAccountTests
{
    private const string Client = "oaiapp_fixture";
    private const string Subject = "account-fixture";
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
    private static HttpResponseMessage Response(object body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(JsonSerializer.Serialize(body)) };

    private sealed class SigningFixture : IDisposable
    {
        private readonly RSA rsa = RSA.Create(2048);
        public string Keys
        {
            get
            {
                var key = rsa.ExportParameters(false);
                return JsonSerializer.Serialize(new { keys = new[] { new { kty = "RSA", kid = "fixture", use = "sig",
                    alg = "RS256", n = Base64UrlEncoder.Encode(key.Modulus), e = Base64UrlEncoder.Encode(key.Exponent) } } });
            }
        }

        public string Token(string nonce, string audience = Client, string issuer = ChatGptOAuth.Issuer,
            bool expired = false, string subject = Subject)
        {
            var now = DateTime.UtcNow;
            return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = issuer, Audience = audience,
                IssuedAt = now.AddMinutes(-4), NotBefore = now.AddMinutes(-4),
                Expires = now.AddMinutes(expired ? -2 : 10),
                Claims = new Dictionary<string, object>
                {
                    ["nonce"] = nonce, ["sub"] = subject, ["email"] = "fixture@example.test", ["email_verified"] = true
                },
                SigningCredentials = new(new RsaSecurityKey(rsa) { KeyId = "fixture" }, SecurityAlgorithms.RsaSha256)
            });
        }
        public void Dispose() => rsa.Dispose();
    }

    private static Dictionary<string, string> Form(string value) => value.TrimStart('?').Split('&')
        .Select(x => x.Split('=', 2)).ToDictionary(x => WebUtility.UrlDecode(x[0]), x => WebUtility.UrlDecode(x[1]));

    [Fact]
    public async Task DynamicRegistrationUsesRealLoopbackAndExchangesWithMatchingPkce()
    {
        using var signer = new SigningFixture();
        using var browser = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<HttpResponseMessage>? browserResponse = null;
        Dictionary<string, string>? auth = null;
        var host = Guid.NewGuid();
        using var client = new ChatGptOAuth(new Handler(async (request, token) =>
        {
            Assert.Equal("auth.openai.com", request.RequestUri!.Host);
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/.well-known/jwks.json", request.RequestUri.AbsolutePath);
                return new(HttpStatusCode.OK) { Content = new StringContent(signer.Keys) };
            }
            Assert.Equal("/api/accounts/oauth/token", request.RequestUri.AbsolutePath);
            var exchange = Form(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("authorization_code", exchange["grant_type"]);
            Assert.Equal("fixture-code", exchange["code"]);
            Assert.Equal(Client, exchange["client_id"]);
            Assert.Equal(auth!["redirect_uri"], exchange["redirect_uri"]);
            Assert.Equal(ChatGptOAuth.Resource, exchange["resource"]);
            Assert.Equal(auth["code_challenge"], Base64UrlEncoder.Encode(
                SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(exchange["code_verifier"]))));
            Assert.False(exchange.ContainsKey("client_secret"));
            return Response(new { id_token = signer.Token(auth["nonce"]), access_token = Guid.NewGuid().ToString("N"),
                refresh_token = Guid.NewGuid().ToString("N"), token_type = "Bearer", expires_in = 3600, scope = ChatGptOAuth.Scope });
        }));
        var registration = await client.SignInAsync(host, null, false, url =>
        {
            Assert.Equal("https://auth.openai.com/api/accounts/authorize", url.GetLeftPart(UriPartial.Path));
            auth = Form(url.Query);
            Assert.Equal("dynamic_agent_client", auth["client_id"]);
            Assert.Equal("KYNOVELT", auth["agent_name_hint"]);
            Assert.Equal($"urn:uuid:{host:D}", auth["ext_agent_host_id"]);
            Assert.Equal("S256", auth["code_challenge_method"]);
            Assert.Equal(43, auth["code_challenge"].Length);
            Assert.NotEqual(auth["nonce"], auth["state"]);
            var redirect = new Uri(auth["redirect_uri"]);
            Assert.Equal("127.0.0.1", redirect.Host);
            Assert.Equal("/auth/callback", redirect.AbsolutePath);
            browserResponse = browser.GetAsync(redirect + $"?code=fixture-code&state={auth["state"]}&client_id={Client}", deadline.Token);
        }, deadline.Token);
        using var callback = await browserResponse!;
        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
        Assert.Equal(Subject, registration.Subject);
        Assert.Equal("fixture@example.test", registration.Email);
        Assert.True(registration.Tokens!.AllowsPlan);
        Assert.Equal(Client, registration.ClientId);
    }

    [Fact]
    public void CallbackRejectsWrongHostPathMethodDuplicateFieldsAndStateReplay()
    {
        string origin = "127.0.0.1:12345";
        var attempt = new ChatGptAttempt(new($"http://{origin}/auth/callback"), Guid.NewGuid(), Client);
        Assert.Null(ChatGptLoopback.GetQuery($"GET /wrong?x=y HTTP/1.1\r\nHost: {origin}", origin));
        Assert.Null(ChatGptLoopback.GetQuery($"POST /auth/callback?x=y HTTP/1.1\r\nHost: {origin}", origin));
        Assert.Null(ChatGptLoopback.GetQuery($"GET /auth/callback?x=y HTTP/1.1\r\nHost: localhost:12345", origin));
        Assert.Null(ChatGptLoopback.GetQuery($"GET http://{origin}/auth/callback?x=y HTTP/1.1\r\nHost: {origin}", origin));
        Assert.Null(attempt.Accept("code=fixture&state=wrong"));
        Assert.Null(attempt.Accept($"code=fixture&state={attempt.State}&state={attempt.State}"));
        Assert.Equal(("fixture", Client), attempt.Accept($"code=fixture&state={attempt.State}"));
        Assert.Null(attempt.Accept($"code=fixture&state={attempt.State}"));
    }

    [Theory]
    [InlineData("other-client")]
    [InlineData("missing")]
    [InlineData("decline")]
    public void ConsentAndRegistrationFailuresAreTerminal(string path)
    {
        var attempt = new ChatGptAttempt(new("http://127.0.0.1:49152/auth/callback"), Guid.NewGuid(),
            path == "missing" ? null : Client);
        var suffix = path == "decline" ? "&error=access_denied&code=ignore" :
            path == "other-client" ? "&code=abc&client_id=oaiapp_different" : "&code=abc";
        var error = Assert.Throws<ChatGptFailure>(() => attempt.Accept("state=" + attempt.State + suffix));
        Assert.Equal(path == "decline" ? ChatGptStatus.ConsentDeclined : ChatGptStatus.InvalidResponse, error.Status);
    }

    [Theory]
    [InlineData("nonce")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("expired")]
    [InlineData("signature")]
    public async Task IdentityValidationRejectsInvalidSignedTokens(string reason)
    {
        using var signer = new SigningFixture();
        using var other = new SigningFixture();
        var id = signer.Token(reason == "nonce" ? "wrong" : "expected", reason == "audience" ? "different" : Client,
            reason == "issuer" ? "https://unexpected.invalid" : ChatGptOAuth.Issuer, reason == "expired");
        var error = await Assert.ThrowsAsync<ChatGptFailure>(() => ChatGptOAuth.ValidateIdentityAsync(
            id, Client, "expected", reason == "signature" ? other.Keys : signer.Keys));
        Assert.Equal(ChatGptStatus.InvalidResponse, error.Status);
        Assert.DoesNotContain(id, error.Message);
    }

    [Theory]
    [InlineData("openid profile email")]
    [InlineData("openid resource.invoke")]
    [InlineData("openid chatgpt.tokens.use.direct")]
    public async Task DeclinedOrIncompletePlanScopeCannotMakeInferenceRequest(string scope)
    {
        var response = JsonSerializer.SerializeToElement(new { scope, id_token = Guid.NewGuid().ToString("N"),
            access_token = Guid.NewGuid().ToString("N") });
        var issued = ChatGptOAuth.ReadTokens(response, null, false);
        Assert.False(issued.AllowsPlan);
        Assert.Null(issued.AccessToken);
        using var client = new ChatGptPlanClient(new Handler((_, _) => throw new InvalidOperationException("Transport was called")));
        var e = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ModelsAsync(issued, default));
        Assert.Equal(ChatGptStatus.IdentityOnly, e.Status);
    }

    [Fact]
    public async Task RefreshRotatesTokensAndUsesTheIssuedClientWithoutBroadeningScope()
    {
        var expired = Tokens() with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) };
        var nextRefresh = Guid.NewGuid().ToString("N");
        using var client = new ChatGptOAuth(new Handler(async (request, ct) =>
        {
            Assert.Equal("https://auth.openai.com/api/accounts/oauth/token", request.RequestUri!.AbsoluteUri);
            var fields = Form(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("refresh_token", fields["grant_type"]);
            Assert.Equal(Client, fields["client_id"]);
            Assert.True(fields["refresh_token"] == expired.RefreshToken);
            Assert.False(fields.ContainsKey("scope"));
            return Response(new { access_token = Guid.NewGuid().ToString("N"), refresh_token = nextRefresh,
                token_type = "Bearer", expires_in = 3600 });
        }));
        var updated = await client.RefreshAsync(new(Client, Subject, null, expired, false), default);
        Assert.True(updated.Tokens!.RefreshToken == nextRefresh);
        Assert.True(updated.Tokens.AllowsPlan);
        Assert.True(updated.Tokens.ExpiresAt > DateTimeOffset.UtcNow);
        Assert.Equal(expired.Scopes, updated.Tokens.Scopes);
    }

    [Fact]
    public async Task RevokedRefreshUsesExplicitErrorAndDoesNotRetry()
    {
        int calls = 0;
        using var client = new ChatGptOAuth(new Handler((_, _) =>
        {
            calls++;
            return Task.FromResult(Response(new { error = "invalid_grant" }, HttpStatusCode.BadRequest));
        }));
        var e = await Assert.ThrowsAsync<ChatGptFailure>(() => client.RefreshAsync(new(Client, Subject, null, Tokens(), false), default));
        Assert.Equal(ChatGptStatus.Revoked, e.Status);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevocationDiscoversOfficialEndpointAndKeepsCredentialsOnIssuer(bool allowed)
    {
        int posts = 0;
        var account = new ChatGptAccount(Client, Subject, null, Tokens(), false);
        using var client = new ChatGptOAuth(new Handler(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("https://auth.openai.com/.well-known/openid-configuration", request.RequestUri!.AbsoluteUri);
                return Response(new { issuer = ChatGptOAuth.Issuer,
                    revocation_endpoint = (allowed ? ChatGptOAuth.Issuer : "https://unexpected.invalid") + "/api/accounts/oauth/revoke" });
            }
            posts++;
            Assert.Equal("auth.openai.com", request.RequestUri!.Host);
            var form = Form(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal(Client, form["client_id"]);
            Assert.Equal("refresh_token", form["token_type_hint"]);
            Assert.True(form["token"] == account.Tokens!.RefreshToken);
            return new(HttpStatusCode.OK);
        }));
        if (allowed) await client.RevokeAsync(account, default);
        else await Assert.ThrowsAsync<ChatGptFailure>(() => client.RevokeAsync(account, default));
        Assert.Equal(allowed ? 1 : 0, posts);
    }

    private static ChatGptTokens Tokens() => new(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"),
        Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.AddHours(1), ChatGptOAuth.Scope.Split(' '));

    [Fact]
    public async Task PlanConnectivityCheckUsesOnlyTheDocumentedTextRequestFields()
    {
        var tokens = Tokens();
        using var client = new ChatGptPlanClient(new Handler(async (request, token) =>
        {
            Assert.Equal(ChatGptPlanClient.ResponsesDestination, request.RequestUri!.AbsoluteUri);
            Assert.Equal(tokens.AccessToken, request.Headers.Authorization!.Parameter);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            Assert.Equal(new[] { "input", "model", "store", "stream" }, root.EnumerateObject().Select(x => x.Name).Order().ToArray());
            Assert.Equal("fixture-model", root.GetProperty("model").GetString());
            Assert.Equal("user", Assert.Single(root.GetProperty("input").EnumerateArray()).GetProperty("role").GetString());
            Assert.True(root.GetProperty("stream").GetBoolean());
            Assert.False(root.GetProperty("store").GetBoolean());
            return Sse(Event(new { type = "private-event-name", content = "private-provider-marker" }) + TextEvent());
        }));

        Assert.Equal("Done.", (await client.CheckAsync(tokens, new("fixture-model", "Fixture"), default)).Text);
        var report = client.Diagnostics.Report();
        Assert.Contains("tools=0 minimal=True", report);
        Assert.Contains("responseMedia=text/event-stream", report);
        Assert.Contains("event=response.completed", report);
        Assert.Contains("event=other", report);
        Assert.Contains("events=2", report);
        Assert.DoesNotContain("private-event-name", report);
        Assert.DoesNotContain("private-provider-marker", report);
    }

    [Fact]
    public async Task InferenceSeparatesHttpSuccessWithUnexpectedMediaFromAnSseParseFailure()
    {
        using var client = new ChatGptPlanClient(new Handler((_, _) =>
            Task.FromResult(Response(new { content = "private-provider-marker" }))));
        var failure = await Assert.ThrowsAsync<ChatGptFailure>(() => client.CheckAsync(Tokens(), new("fixture-model", "Fixture"), default));
        Assert.Equal(ChatGptStatus.InvalidResponse, failure.Status);
        var report = client.Diagnostics.Report();
        Assert.Contains("Inference HTTP 200", report);
        Assert.Contains("responseMedia=text/plain", report);
        Assert.Contains("rejection=ContentType", report);
        Assert.DoesNotContain("streamBytes=", report);
        Assert.DoesNotContain("private-provider-marker", report);
    }

    [Fact]
    public async Task InferenceAcceptsAValidCompletedStreamWithoutContentType()
    {
        using var client = new ChatGptPlanClient(new Handler((_, _) =>
        {
            var response = Sse(TextEvent());
            response.Content.Headers.ContentType = null;
            return Task.FromResult(response);
        }));

        var result = await client.ContinueAsync(Tokens(), new("fixture-model", "Fixture"), Turn(), default);
        Assert.Equal("Done.", result.Text);
        Assert.Contains("Inference responseMedia=absent", client.Diagnostics.Report());
        Assert.Contains("Inference event=response.completed", client.Diagnostics.Report());
    }

    [Theory]
    [InlineData(null, "MissingCompletion")]
    [InlineData("application/json", "ContentType")]
    [InlineData("invalid type", "ContentType")]
    public async Task HeaderlessOrMislabeledPlainJsonCannotCompleteInference(string? media, string expectedRejection)
    {
        using var client = new ChatGptPlanClient(new Handler((_, _) =>
        {
            var response = Response(new { type = "response.completed", response = new { status = "completed" } });
            response.Content.Headers.ContentType = null;
            if (media != null) Assert.True(response.Content.Headers.TryAddWithoutValidation("Content-Type", media));
            return Task.FromResult(response);
        }));

        var failure = await Assert.ThrowsAsync<ChatGptFailure>(() => client.CheckAsync(Tokens(), new("fixture-model", "Fixture"), default));
        Assert.Equal(ChatGptStatus.InvalidResponse, failure.Status);
        Assert.Contains("Inference rejection=" + expectedRejection, client.Diagnostics.Report());
    }

    [Theory]
    [InlineData("response.incomplete", "incomplete")]
    [InlineData("response.failed", "failed")]
    [InlineData("response.completed", "incomplete")]
    [InlineData("response.output_item.done", "completed")]
    public async Task StreamRequiresCompletedTerminalEvent(string type, string status)
    {
        using var client = new ChatGptPlanClient(new Handler((_, _) => Task.FromResult(Sse(
            Event(new { type, response = new { status, output = Array.Empty<object>() } })) )));
        var e = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ContinueAsync(Tokens(), new("fixture-model", "Fixture"), Turn(), default));
        Assert.Equal(ChatGptStatus.InvalidResponse, e.Status);
    }

    [Fact]
    public async Task StreamsOnlyCompletedCallsAndReplaysCorrelatedResultsOverStatelessResponses()
    {
        int requests = 0;
        var tokens = Tokens();
        using var client = new ChatGptPlanClient(new Handler(async (request, token) =>
        {
            Assert.Equal(ChatGptPlanClient.ResponsesDestination, request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
            Assert.True(request.Headers.Authorization.Parameter == tokens.AccessToken);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = body.RootElement;
            Assert.DoesNotContain(tokens.AccessToken!, root.GetRawText());
            Assert.True(root.GetProperty("stream").GetBoolean());
            Assert.False(root.GetProperty("store").GetBoolean());
            Assert.False(root.TryGetProperty("previous_response_id", out _));
            Assert.False(root.TryGetProperty("max_output_tokens", out _));
            var namespaced = Assert.Single(root.GetProperty("tools").EnumerateArray());
            Assert.Equal("namespace", namespaced.GetProperty("type").GetString());
            Assert.Equal("file_create", namespaced.GetProperty("tools")[0].GetProperty("name").GetString());
            var input = root.GetProperty("input");
            Assert.Equal("user", input[0].GetProperty("role").GetString());
            if (++requests == 1)
                return Sse(Event(new { type = "response.function_call_arguments.delta", delta = "{partial" }) +
                    CallEvent("""{"fileName":"proof.txt","content":"fixture"}"""));
            Assert.Equal("call-one", input[1].GetProperty("call_id").GetString());
            Assert.Equal("function_call_output", input[2].GetProperty("type").GetString());
            Assert.Equal("call-one", input[2].GetProperty("call_id").GetString());
            Assert.Contains("Verified", input[2].GetProperty("output").GetString());
            return Sse(TextEvent());
        }));
        var first = await client.ContinueAsync(tokens, new("fixture-model", "Fixture"), Turn(), default);
        Assert.Equal("file.create", Assert.Single(first.Calls).Name);
        var final = await client.ContinueAsync(tokens, new("fixture-model", "Fixture"), Turn() with
        {
            Exchanges = [new(first, [new("Verified", "None", "independently checked", true, 7)])]
        }, default);
        Assert.Equal("Done.", final.Text);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task MalformedCompletedToolArgumentsCannotReachDispatcher()
    {
        using var client = new ChatGptPlanClient(new Handler((_, _) => Task.FromResult(Sse(CallEvent("{partial")))));
        var e = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ContinueAsync(Tokens(), new("fixture-model", "Fixture"), Turn(), default));
        Assert.Equal(ChatGptStatus.InvalidResponse, e.Status);
    }

    [Fact]
    public async Task CancellingAnOpenStreamCannotReturnAnIncompleteToolCall()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new ChatGptPlanClient(new Handler((_, _) =>
        {
            var delta = Event(new { type = "response.function_call_arguments.delta", delta = "{partial" });
            var content = new StreamContent(new PendingStream(System.Text.Encoding.UTF8.GetBytes(delta), pending));
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }));
        var reply = client.ContinueAsync(Tokens(), new("fixture-model", "Fixture"), Turn(), cancellation.Token);
        await pending.Task.WaitAsync(timeout.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reply);
    }

    private sealed class PendingStream(byte[] first, TaskCompletionSource pending) : MemoryStream(first)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int length = await base.ReadAsync(buffer, cancellationToken);
            if (length != 0) return length;
            pending.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    [Theory]
    [InlineData("subscription_sharing_usage_limit_exceeded", ChatGptStatus.LimitReached)]
    [InlineData("subscription_sharing_usage_unavailable", ChatGptStatus.Unavailable)]
    public async Task StreamedUsageFailureDoesNotReleaseAnEarlierToolItem(string code, ChatGptStatus expected)
    {
        var earlier = Event(new { type = "response.output_item.done", item = new { type = "function_call" } });
        var terminal = Event(new { type = "response.failed", response = new { status = "failed", error = new { code } } });
        using var client = new ChatGptPlanClient(new Handler((_, _) => Task.FromResult(Sse(earlier + terminal))));
        var failure = await Assert.ThrowsAsync<ChatGptFailure>(() =>
            client.ContinueAsync(Tokens(), new("fixture-model", "Fixture"), Turn(), default));
        Assert.Equal(expected, failure.Status);
    }

    [Theory]
    [InlineData(429, "subscription_sharing_usage_limit_exceeded", ChatGptStatus.LimitReached)]
    [InlineData(403, "subscription_sharing_user_not_eligible", ChatGptStatus.Ineligible)]
    [InlineData(403, "chatpass_v2_scope_not_authorized", ChatGptStatus.Revoked)]
    public async Task PlanErrorsSurfaceSanitizedStatusWithoutFallback(int status, string code, ChatGptStatus expected)
    {
        int calls = 0;
        var tokens = Tokens();
        using var client = new ChatGptPlanClient(new Handler((_, _) =>
        {
            calls++;
            return Task.FromResult(Response(new { error = new { code, message = tokens.AccessToken } }, (HttpStatusCode)status));
        }));
        var e = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ContinueAsync(tokens, new("fixture-model", "Fixture"), Turn(), default));
        Assert.Equal(expected, e.Status);
        Assert.Equal(status, e.HttpStatus);
        Assert.DoesNotContain(tokens.AccessToken!, e.Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ReturningSignInSendsIdTokenHintWithoutAgentNameHint()
    {
        using var signer = new SigningFixture();
        using var browser = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<HttpResponseMessage>? browserResponse = null;
        Dictionary<string, string>? auth = null;
        var host = Guid.NewGuid();
        var priorTokens = Tokens() with { IdToken = "prior-id-token-hint" };
        var existing = new ChatGptAccount(Client, Subject, "fixture@example.test", priorTokens, true);
        using var client = new ChatGptOAuth(new Handler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = new StringContent(signer.Keys) };
            return Response(new
            {
                id_token = signer.Token(auth!["nonce"]),
                access_token = Guid.NewGuid().ToString("N"),
                refresh_token = Guid.NewGuid().ToString("N"),
                token_type = "Bearer",
                expires_in = 3600,
                scope = ChatGptOAuth.Scope
            });
        }));
        var renewed = await client.SignInAsync(host, existing, false, url =>
        {
            auth = Form(url.Query);
            Assert.Equal(Client, auth["client_id"]);
            Assert.Equal("prior-id-token-hint", auth["id_token_hint"]);
            Assert.False(auth.ContainsKey("agent_name_hint"));
            var redirect = new Uri(auth["redirect_uri"]);
            browserResponse = browser.GetAsync(redirect + $"?code=returning-code&state={auth["state"]}&client_id={Client}", deadline.Token);
        }, deadline.Token);
        using var callback = await browserResponse!;
        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
        Assert.Equal(Client, renewed.ClientId);
        Assert.Equal(Subject, renewed.Subject);

        var initialUrl = new ChatGptAttempt(new("http://127.0.0.1:49152/auth/callback"), host, null).Authorize(false, "ignored-hint");
        var initialParams = Form(initialUrl.Query);
        Assert.Equal("dynamic_agent_client", initialParams["client_id"]);
        Assert.Equal("KYNOVELT", initialParams["agent_name_hint"]);
        Assert.False(initialParams.ContainsKey("id_token_hint"));
    }

    [Theory]
    [InlineData(604800, true)]
    [InlineData(31536000, true)]
    [InlineData(0, false)]
    [InlineData(31536001, false)]
    public void ReadTokensAcceptsPositiveExpiresInUpToOneYear(int expiresIn, bool valid)
    {
        var body = JsonSerializer.SerializeToElement(new
        {
            id_token = Guid.NewGuid().ToString("N"),
            access_token = Guid.NewGuid().ToString("N"),
            refresh_token = Guid.NewGuid().ToString("N"),
            token_type = "Bearer",
            expires_in = expiresIn,
            scope = ChatGptOAuth.Scope
        });
        if (valid)
        {
            var tokens = ChatGptOAuth.ReadTokens(body, null, false);
            Assert.True(tokens.ExpiresAt > DateTimeOffset.UtcNow.AddSeconds(expiresIn - 30));
        }
        else
        {
            var error = Assert.Throws<ChatGptFailure>(() => ChatGptOAuth.ReadTokens(body, null, false));
            Assert.Equal(ChatGptStatus.InvalidResponse, error.Status);
        }
    }

    [Fact]
    public async Task RevocationAcceptsHttp204NoContent()
    {
        var account = new ChatGptAccount(Client, Subject, null, Tokens(), false);
        using var client = new ChatGptOAuth(new Handler((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(Response(new
                {
                    issuer = ChatGptOAuth.Issuer,
                    revocation_endpoint = ChatGptOAuth.Issuer + "/api/accounts/oauth/revoke"
                }));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }));
        await client.RevokeAsync(account, default);
    }

    [Theory]
    [InlineData(429, """{"detail":"usage_limit_reached"}""", ChatGptStatus.LimitReached)]
    [InlineData(429, """{"error":{"type":"insufficient_quota"}}""", ChatGptStatus.LimitReached)]
    [InlineData(403, """{"detail":"subscription_sharing_user_not_eligible"}""", ChatGptStatus.Ineligible)]
    [InlineData(403, """{"error":{"code":"chatpass_v2_workspace_ineligible"}}""", ChatGptStatus.Ineligible)]
    [InlineData(401, """{"detail":"Invalid authentication credentials"}""", ChatGptStatus.Expired)]
    public async Task DetailAndErrorTypeClassifyFailuresCleanly(int status, string json, ChatGptStatus expected)
    {
        using var client = new ChatGptPlanClient(new Handler((_, _) =>
            Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json) })));
        var e = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ContinueAsync(Tokens(), new("fixture-model", "Fixture"), Turn(), default));
        Assert.Equal(expected, e.Status);
        Assert.Equal(status, e.HttpStatus);
    }

    [Theory]
    [InlineData("""{"error":{"code":"rate_limit_exceeded"}}""", 45, ChatGptStatus.RateLimited, 45)]
    [InlineData("""{"error":{"code":"slow_down"}}""", 12, ChatGptStatus.RateLimited, 12)]
    [InlineData("""{"detail":"Too many requests"}""", null, ChatGptStatus.RateLimited, null)]
    [InlineData("""{"error":{"code":"insufficient_quota"}}""", 60, ChatGptStatus.LimitReached, 60)]
    public async Task Http429DistinguishesTemporaryRateLimitAndRetryAfterFromQuotaLimit(
        string json, int? retryAfterHeader, ChatGptStatus expectedStatus, int? expectedRetryAfter)
    {
        int calls = 0;
        using var client = new ChatGptPlanClient(new Handler((_, _) =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(json) };
            if (retryAfterHeader is { } seconds)
                response.Headers.TryAddWithoutValidation("Retry-After", seconds.ToString());
            return Task.FromResult(response);
        }));
        var e = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ContinueAsync(Tokens(), new("fixture-model", "Fixture"), Turn(), default));
        Assert.Equal(expectedStatus, e.Status);
        Assert.Equal(429, e.HttpStatus);
        Assert.Equal(expectedRetryAfter, e.RetryAfterSeconds);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task TransportErrorsMapToConnectionFailed()
    {
        using var client = new ChatGptPlanClient(new Handler((_, _) => throw new HttpRequestException("dns failed")));
        var modelsErr = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ModelsAsync(Tokens(), default));
        Assert.Equal(ChatGptStatus.ConnectionFailed, modelsErr.Status);
        var continueErr = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ContinueAsync(Tokens(), new("fixture-model", "Fixture"), Turn(), default));
        Assert.Equal(ChatGptStatus.ConnectionFailed, continueErr.Status);
    }

    [Fact]
    public async Task SseSupportsCaseInsensitiveHeaderSingleSpaceTrimDoneAndLargeEncryptedReasoning()
    {
        string encrypted = new string('x', 120 * 1024);
        string completedWithReasoning = JsonSerializer.Serialize(new
        {
            type = "response.completed",
            response = new
            {
                status = "completed",
                output = new object[]
                {
                    new { type = "reasoning", encrypted_content = encrypted },
                    new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "Done." } } }
                }
            }
        });
        string sse = "data: [DONE]\n\n" +
            "data:  " + completedWithReasoning + "\r\n\r\n" +
            "data: [DONE]\n\n";
        using var client = new ChatGptPlanClient(new Handler((_, _) =>
        {
            var content = new StringContent(sse);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse("TEXT/EVENT-STREAM; charset=utf-8");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }));
        var reply = await client.ContinueAsync(Tokens(), new("fixture-model", "Fixture"), Turn(), default);
        Assert.Equal("Done.", reply.Text);

        // Without encrypted_content, exceeding Turn().MaxOutputBytes (96 KiB) still throws AgentLimitException.
        string oversizedText = new string('y', 120 * 1024);
        string unencryptedOversized = JsonSerializer.Serialize(new
        {
            type = "response.completed",
            response = new
            {
                status = "completed",
                output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = oversizedText } } } }
            }
        });
        using var limitedClient = new ChatGptPlanClient(new Handler((_, _) => Task.FromResult(Sse("data: " + unencryptedOversized + "\n\n"))));
        await Assert.ThrowsAsync<KYNOVELT.Core.AgentLimitException>(() =>
            limitedClient.ContinueAsync(Tokens(), new("fixture-model", "Fixture"), Turn(), default));
    }

    [Fact]
    public async Task ModelsAsyncRejectsApiKeyCatalogAndRequiresListedSubscriptionSlug()
    {
        using var dataClient = new ChatGptPlanClient(new Handler((_, _) => Task.FromResult(Response(new
        {
            @object = "list",
            data = new object[]
            {
                new { id = "gpt-5.4", @object = "model" },
                new { id = "gpt-5.4-mini", display_name = "GPT-5.4 Mini", visibility = "list" },
                new { id = "hidden-model", visibility = "hide" }
            }
        }))));
        var mismatch = await Assert.ThrowsAsync<ChatGptFailure>(() => dataClient.ModelsAsync(Tokens(), default));
        Assert.Equal(ChatGptStatus.InvalidResponse, mismatch.Status);
        Assert.Contains("ModelCatalog failed", dataClient.Diagnostics.Report());

        using var fallbackClient = new ChatGptPlanClient(new Handler((_, _) => Task.FromResult(Response(new
        {
            models = new object[]
            {
                new { slug = "gpt-6.1-sol", visibility = "list" },
                new { slug = "missing-visibility" },
                new { id = "id-only", visibility = "list" },
                new { slug = "hidden", display_name = "Hidden", visibility = "hide" }
            }
        }))));
        var fallbackModels = await fallbackClient.ModelsAsync(Tokens(), default);
        Assert.Single(fallbackModels);
        Assert.Contains("received=4 listed=1", fallbackClient.Diagnostics.Report());
        Assert.Equal(("gpt-6.1-sol", "gpt-6.1-sol"), (fallbackModels[0].Slug, fallbackModels[0].DisplayName));
    }

    [Theory]
    [InlineData(600 * 1024, true)]
    [InlineData(2 * 1024 * 1024, false)]
    public async Task ModelCatalogAcceptsLargeMetadataAndRetainsAHardBodyLimit(int metadataBytes, bool accepted)
    {
        const string marker = "fixture-catalog-metadata";
        const int limit = 2 * 1024 * 1024;
        using var client = new ChatGptPlanClient(new Handler((_, _) => Task.FromResult(Response(new
        {
            models = new[] { new { slug = "fixture-model", visibility = "list", description = marker + new string('x', metadataBytes) } }
        }))));

        if (accepted)
        {
            var model = Assert.Single(await client.ModelsAsync(Tokens(), default));
            Assert.Equal("fixture-model", model.Slug);
            Assert.Contains("ModelRequest bodyBytes=", client.Diagnostics.Report());
        }
        else
        {
            var failure = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ModelsAsync(Tokens(), default));
            Assert.Equal(ChatGptStatus.InvalidResponse, failure.Status);
            Assert.Contains($"ModelRequest body exceeded limitBytes={limit}", client.Diagnostics.Report());
            Assert.DoesNotContain("ModelCatalog started", client.Diagnostics.Report());
        }
        Assert.DoesNotContain(marker, client.Diagnostics.Report());
    }

    [Fact]
    public async Task OAuthNeverCopiesProviderControlledErrorsIntoDiagnostics()
    {
        const string secret = "private_callback_marker";
        using var oauth = new ChatGptOAuth(new Handler((_, _) =>
            Task.FromResult(Response(new { error = secret }, HttpStatusCode.BadRequest))));
        var attempt = new ChatGptAttempt(new("http://127.0.0.1:41000/auth/callback"), Guid.NewGuid(), Client);
        var failure = await Assert.ThrowsAsync<ChatGptFailure>(() => oauth.ExchangeAsync(attempt, ("code", Client), null, default));
        Assert.DoesNotContain(secret, failure.Message + oauth.Diagnostics.Report());
        Assert.Contains("OAuth error unclassified", oauth.Diagnostics.Report());
        Assert.DoesNotContain("SigningKeys started", oauth.Diagnostics.Report());
    }

    [Fact]
    public async Task BrowserLaunchFailureIsDistinguishedFromMissingCallback()
    {
        using var oauth = new ChatGptOAuth(new Handler((_, _) => throw new InvalidOperationException()));
        await Assert.ThrowsAsync<IOException>(() => oauth.SignInAsync(Guid.NewGuid(), null, false,
            _ => throw new IOException("private browser arguments"), default));
        var report = oauth.Diagnostics.Report();
        Assert.Contains("LoopbackListener completed", report);
        Assert.Contains("BrowserLaunch failed", report);
        Assert.DoesNotContain("BrowserCallback started", report);
        Assert.DoesNotContain("private browser arguments", report);
    }

    [Fact]
    public async Task TokenEndpointErrorsPreserveSafeCodeAndNonJsonHttpStatus()
    {
        using var jsonErrClient = new ChatGptOAuth(new Handler((_, _) =>
            Task.FromResult(Response(new { error = "invalid_client" }, HttpStatusCode.BadRequest))));
        var attempt = new ChatGptAttempt(new("http://127.0.0.1:41000/auth/callback"), Guid.NewGuid(), Client);
        var ex1 = await Assert.ThrowsAsync<ChatGptFailure>(() => jsonErrClient.ExchangeAsync(attempt, ("code-1", Client), null, default));
        Assert.Equal(ChatGptStatus.Unavailable, ex1.Status);
        Assert.Equal(400, ex1.HttpStatus);
        Assert.Contains("invalid_client", ex1.Message, StringComparison.Ordinal);

        using var htmlErrClient = new ChatGptOAuth(new Handler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>Bad Gateway</html>") })));
        var ex2 = await Assert.ThrowsAsync<ChatGptFailure>(() => htmlErrClient.ExchangeAsync(attempt, ("code-2", Client), null, default));
        Assert.Equal(ChatGptStatus.Unavailable, ex2.Status);
        Assert.Equal(502, ex2.HttpStatus);
        Assert.Contains("502", ex2.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignInReportsSanitizedProgressWithoutSecrets()
    {
        using var signer = new SigningFixture();
        using var browser = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var progress = new List<string>();
        var accessToken = "at-secret-progress-check";
        string? capturedNonce = null;
        using var client = new ChatGptOAuth(new Handler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = new StringContent(signer.Keys) };
            return Response(new
            {
                id_token = signer.Token(capturedNonce!),
                access_token = accessToken,
                refresh_token = "rt-secret-progress-check",
                token_type = "Bearer",
                expires_in = 3600,
                scope = ChatGptOAuth.Scope
            });
        }));
        Task<HttpResponseMessage>? browserResponse = null;
        var account = await client.SignInAsync(Guid.NewGuid(), null, false, url =>
        {
            var q = Form(url.Query);
            capturedNonce = q["nonce"];
            browserResponse = browser.GetAsync(new Uri(q["redirect_uri"]) + $"?code=secret-code-123&state={Uri.EscapeDataString(q["state"])}&client_id={Client}", deadline.Token);
        }, msg => progress.Add(msg), deadline.Token);
        using var callback = await browserResponse!;
        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
        Assert.True(account.Tokens?.AllowsPlan);
        string report = client.Diagnostics.Report();
        Assert.Contains("BrowserCallback completed", report);
        Assert.Contains("TokenExchange HTTP 200", report);
        Assert.Contains("IdentityValidation completed", report);
        Assert.Contains("plan=True", report);
        foreach (var secret in new[] { capturedNonce!, accessToken, "rt-secret-progress-check", "secret-code-123", Client, Subject })
            Assert.DoesNotContain(secret, report, StringComparison.Ordinal);
        Assert.True(progress.Count >= 4);
        foreach (var msg in progress)
        {
            Assert.DoesNotContain("secret-code-123", msg, StringComparison.Ordinal);
            Assert.DoesNotContain(accessToken, msg, StringComparison.Ordinal);
            Assert.DoesNotContain("rt-secret-progress-check", msg, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("""{"type":"error","error":{"code":"server_error","type":"server_error","message":"private-upstream-detail"}}""", ChatGptStatus.Unavailable, "code=server_error")]
    [InlineData("""{"type":"error","error":{"code":"context_length_exceeded","message":"private-upstream-detail"}}""", ChatGptStatus.InvalidResponse, "code=context_length_exceeded")]
    [InlineData("""{"type":"error","error":{"code":"invalid_request_error","message":"private-upstream-detail"}}""", ChatGptStatus.Unsupported, "code=invalid_request_error")]
    [InlineData("""{"type":"error","code":"rate_limit_exceeded","detail":"private-upstream-detail"}""", ChatGptStatus.RateLimited, "code=rate_limit_exceeded")]
    [InlineData("""{"type":"response.failed","response":{"status":"failed","error":{"code":"server_error","type":"server_error","message":"private-upstream-detail"}},"output":[]}""", ChatGptStatus.Unavailable, "code=server_error")]
    [InlineData("""{"type":"response.incomplete","response":{"status":"incomplete","incomplete_details":{"reason":"max_output_tokens"},"output":[]}}""", ChatGptStatus.InvalidResponse, "code=max_output_tokens")]
    [InlineData("""{"type":"response.incomplete","response":{"status":"incomplete","incomplete_details":{"reason":"max_tokens"},"output":[]}}""", ChatGptStatus.InvalidResponse, "code=max_tokens")]
    [InlineData("""{"type":"response.incomplete","response":{"status":"incomplete","incomplete_details":{"reason":"content_filter"},"output":[]}}""", ChatGptStatus.Unavailable, "code=content_filter")]
    public async Task SseErrorEventsAndIncompleteResponsesLogSanitizedCodeWithoutLeakingProviderText(
        string eventJson, ChatGptStatus expectedStatus, string expectedDiagnostic)
    {
        using var client = new ChatGptPlanClient(new Handler((_, _) => Task.FromResult(Sse("data: " + eventJson + "\n\n"))));
        var failure = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ContinueAsync(Tokens(), new("fixture-model", "Fixture"), Turn(), default));
        Assert.Equal(expectedStatus, failure.Status);
        var report = client.Diagnostics.Report();
        Assert.Contains("Inference error sse " + expectedDiagnostic, report);
        Assert.DoesNotContain("private-upstream-detail", failure.Message + report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("max_output_tokens", ChatGptStatus.InvalidResponse, "maximum output token limit")]
    [InlineData("max_tokens", ChatGptStatus.InvalidResponse, "maximum output token limit")]
    [InlineData("content_filter", ChatGptStatus.Unavailable, "content policy filtered")]
    public async Task ResponseIncompleteReasonsPreserveActionableStatusAndSafeCode(
        string reason, ChatGptStatus expectedStatus, string expectedMessageFragment)
    {
        string payload = JsonSerializer.Serialize(new
        {
            type = "response.incomplete",
            response = new { status = "incomplete", incomplete_details = new { reason }, output = Array.Empty<object>() }
        });
        using var client = new ChatGptPlanClient(new Handler((_, _) => Task.FromResult(Sse("data: " + payload + "\n\n"))));
        var failure = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ContinueAsync(Tokens(), new("fixture-model", "Fixture"), Turn(), default));
        Assert.Equal(expectedStatus, failure.Status);
        Assert.Equal(reason, failure.SafeCode);
        Assert.Contains(expectedMessageFragment, failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"Inference error sse code={reason}", client.Diagnostics.Report(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"code":"context_length_exceeded","message":"secret-upstream-detail-400"}}""", 400)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":{"message":"This model's maximum context length is 128000 tokens. secret-upstream-detail-400"}}""", 400)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, """{"error":{"message":"Payload too large secret-upstream-detail-413"}}""", 413)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "", 413)]
    public async Task HttpContextLengthAndPayloadLimitErrorsPreserveInvalidResponseAndSanitizedDiagnostics(
        HttpStatusCode statusCode, string rawBody, int expectedHttpStatus)
    {
        var tokens = Tokens();
        using var client = new ChatGptPlanClient(new Handler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(rawBody, System.Text.Encoding.UTF8, "application/json")
            })));
        var failure = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ContinueAsync(tokens, new("fixture-model", "Fixture"), Turn(), default));
        Assert.Equal(ChatGptStatus.InvalidResponse, failure.Status);
        Assert.Equal(expectedHttpStatus, failure.HttpStatus);
        Assert.Equal("context_length_exceeded", failure.SafeCode);
        Assert.Contains("context length limit", failure.Message, StringComparison.OrdinalIgnoreCase);
        string report = client.Diagnostics.Report();
        Assert.Contains($"Inference error http={expectedHttpStatus} code=context_length_exceeded", report, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-upstream-detail", failure.Message + report, StringComparison.Ordinal);
        Assert.DoesNotContain(tokens.AccessToken!, failure.Message + report, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(400, """{"error":{"code":"context_length_exceeded","message":"remote-secret-payload"}}""")]
    [InlineData(400, """{"error":{"message":"This model's maximum context length is exceeded remote-secret-payload"}}""")]
    [InlineData(400, """{"error":{"message":"prompt is too long: 210000 tokens remote-secret-payload"}}""")]
    [InlineData(400, """{"error":{"status":"RESOURCE_EXHAUSTED","message":"remote-secret-payload"}}""")]
    [InlineData(413, """{"error":{"message":"Entity too large remote-secret-payload"}}""")]
    [InlineData(413, "<html>Request Entity Too Large remote-secret-payload</html>")]
    public async Task ByokHttpProviderContextAndPayloadLimitsReturnBudgetFailureWithoutEchoingRemoteText(int status, string rawBody)
    {
        string apiKey = "sk-byok-context-secret-" + Guid.NewGuid().ToString("N");
        var settings = ProviderSettings.From("OpenAI", "https://provider.invalid/v1", "fixture-model", 10);
        int sends = 0;
        string bodyWithKey = rawBody.Contains("remote-secret-payload", StringComparison.Ordinal)
            ? rawBody.Replace("remote-secret-payload", "remote-secret-payload " + apiKey, StringComparison.Ordinal)
            : rawBody + " " + apiKey;
        using var http = new HttpClient(new Handler((_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(bodyWithKey, System.Text.Encoding.UTF8, "application/json")
            });
        }));
        var provider = HttpProvider.Create(http, settings, apiKey);
        var failure = await Assert.ThrowsAsync<ProviderFailure>(() => provider.ContinueAsync(Turn(), default));
        Assert.Equal(FailureKind.Budget, failure.Kind);
        Assert.Equal($"HTTP {status}. Request exceeded the model's context or payload limit.", failure.Message);
        Assert.DoesNotContain("remote-secret-payload", failure.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(apiKey, failure.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task ChatGptPlanClientRejectsImageInputWithCapabilityFailureAndZeroFallbackCalls()
    {
        int calls = 0;
        using var client = new ChatGptPlanClient(new Handler((_, _) =>
        {
            calls++;
            return Task.FromResult(Sse(TextEvent()));
        }));
        var png = new AgentPng(Convert.FromBase64String(VisionProtocolTests.Pixel));
        var draft = Turn() with { TaskId = Guid.NewGuid() };
        var route = new ImageRoute(Guid.NewGuid(), "ChatGPT plan", "fixture-model", ChatGptPlanClient.ResponsesDestination);
        var approved = new ApprovedAgentImage(png, Guid.NewGuid(), draft.TaskId, route, ApprovedAgentImage.Digest(draft),
            DateTimeOffset.UtcNow.AddMinutes(1), TimeProvider.System);
        var requestWithImage = draft with { Image = approved };

        var failure = await Assert.ThrowsAsync<ProviderFailure>(() =>
            client.ContinueAsync(Tokens(), new("fixture-model", "Fixture", InputModalities: ["text"]), requestWithImage, default));
        Assert.Equal(FailureKind.Capability, failure.Kind);
        Assert.Contains("does not advertise image input", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task SseErrorEventEchoingSecretIsRejectedWithoutLeaking()
    {
        var tokens = Tokens();
        string leaked = JsonSerializer.Serialize(new { type = "error", error = new { code = "server_error", message = "echo " + tokens.AccessToken } });
        using var client = new ChatGptPlanClient(new Handler((_, _) => Task.FromResult(Sse("data: " + leaked + "\n\n"))));
        var failure = await Assert.ThrowsAsync<ChatGptFailure>(() => client.ContinueAsync(tokens, new("fixture-model", "Fixture"), Turn(), default));
        Assert.Equal(ChatGptStatus.InvalidResponse, failure.Status);
        Assert.DoesNotContain(tokens.AccessToken!, failure.Message + client.Diagnostics.Report(), StringComparison.Ordinal);
    }

    private static AgentRequest Turn() => new("Make a fixture", [], [FileCreationSchema.Definition], [],
        AgentLimits.Default.MaxContextBytes, AgentLimits.Default.MaxOutputBytes);
    private static string Event(object data) => "data: " + JsonSerializer.Serialize(data) + "\r\n\r\n";
    private static HttpResponseMessage Sse(string text)
    {
        var content = new StringContent(text);
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new(HttpStatusCode.OK) { Content = content };
    }
    private static string CallEvent(string args) => Event(new
    {
        type = "response.completed",
        response = new { status = "completed", output = new[] { new { type = "function_call", status = "completed",
            @namespace = "kynovelt", name = "file_create", call_id = "call-one", arguments = args } } }
    });
    private static string TextEvent() => "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Done.\"}]}]}}\n\n";
}
