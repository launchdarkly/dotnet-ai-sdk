using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.AI.TestHelpers;
using Microsoft.Extensions.AI;
using Xunit;

namespace LaunchDarkly.AI.Server.ExtensionsAI.Tests
{
    /// <summary>
    /// A failed or cancelled run of the IChatClient handler: the spans it ends carry
    /// <c>error.type</c> and the status code, a cancellation is labelled <c>cancelled</c> on every
    /// span it ends, and through <c>InvokeAsync</c> the run sends its error, duration and spent
    /// tokens, never a success.
    /// </summary>
    public sealed class HandlerFailureTests : HandlerHarness, IDisposable
    {
        private const string Duration = "$ld:ai:duration:total";
        private const string Success = "$ld:ai:generation:success";
        private const string Error = "$ld:ai:generation:error";
        private const string TokensTotal = "$ld:ai:tokens:total";
        private const string TokensInput = "$ld:ai:tokens:input";
        private const string TokensOutput = "$ld:ai:tokens:output";

        private readonly SpanRecorder _spans = new SpanRecorder();

        public void Dispose() => _spans.Dispose();

        private static void AssertCancelled(Activity span)
        {
            Assert.Equal(ActivityStatusCode.Error, span.Status);
            Assert.Equal("cancelled", span.AttrString("error.type"));
            Assert.Equal(true, span.Attr("launchdarkly.run.cancelled"));
            Assert.Null(span.Attr("launchdarkly.stream.abandoned"));
        }

        private FakeLdClient UseConfigWithTool(string tool = "lookup")
        {
            var fake = UseFakeClient();
            fake.Variations[Fixtures.ConfigKey] = Fixtures.EnabledConfig(edit: j =>
                j["tools"] = new JsonObject { [tool] = Fixtures.ToolJson(tool) });
            fake.ClearTracks();
            return fake;
        }

        private Task<ProviderResponse> InvokeAsync(
            IReadOnlyDictionary<string, ToolHandler>? tools = null,
            CancellationToken cancellationToken = default) =>
            LdAi.Config(new ConfigArgs { Key = Fixtures.ConfigKey, Handler = Handler(), ToolHandlers = tools })
                .InvokeAsync("hi", Fixtures.UserContext, cancellationToken: cancellationToken);

        // A tool that cancels the run's token while it runs, as an app cancelling mid-call would.
        private static FunctionTool CancellingTool(CancellationTokenSource source) =>
            new FunctionTool((_, ct) =>
            {
                source.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.FromResult<object?>("never");
            });

        [Fact]
        public async Task CancelledInvokeIsAFailureLabelledCancelled()
        {
            var fake = UseConfigWithTool();
            Chat.ThenThrow(new OperationCanceledException("stopped"));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InvokeAsync());

            Assert.Single(fake.Events(Error));
            Assert.Single(fake.Events(Duration));
            Assert.Empty(fake.Events(Success));
            Assert.Empty(fake.EventsStartingWith("$ld:ai:tokens:"));
            Assert.Empty(_spans.Open);
            AssertCancelled(_spans.Root);
            AssertCancelled(_spans.Named("chat ").Single());
        }

        [Fact]
        public async Task CancelledDuringAToolCallLabelsTheToolAndRootAndSendsTheFirstTurnsTokens()
        {
            var fake = UseConfigWithTool();
            using var source = new CancellationTokenSource();
            Chat.ThenToolCall("lookup").ThenText("never");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                InvokeAsync(new Dictionary<string, ToolHandler> { ["lookup"] = CancellingTool(source) }, source.Token));

            var tool = _spans.Single("execute_tool lookup");
            AssertCancelled(tool);
            Assert.NotEqual("tool_error", tool.AttrString("error.type"));
            AssertCancelled(_spans.Root);
            Assert.Equal(ActivityStatusCode.Ok, Assert.Single(_spans.Named("chat ")).Status);
            Assert.Empty(_spans.Open);

            Assert.Single(fake.Events(Error));
            Assert.Single(fake.Events(Duration));
            Assert.Empty(fake.Events(Success));
            Assert.Equal(2.0, Assert.Single(fake.Events(TokensTotal)).Metric);
            Assert.Equal(1.0, Assert.Single(fake.Events(TokensInput)).Metric);
            Assert.Equal(1.0, Assert.Single(fake.Events(TokensOutput)).Metric);
            Assert.Equal(2L, Convert.ToInt64(_spans.Root.Attr("gen_ai.usage.total_tokens")));
        }

        [Fact]
        public async Task ATokenCancelledBeforeTheNextTurnEndsTheRunCancelled()
        {
            var fake = UseConfigWithTool();
            using var source = new CancellationTokenSource();
            Chat.ThenToolCall("lookup").Then(request =>
            {
                request.CancellationToken.ThrowIfCancellationRequested();
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, "never"));
            });
            var tool = new FunctionTool((_, _) =>
            {
                source.Cancel();
                return Task.FromResult<object?>("done");
            });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                InvokeAsync(new Dictionary<string, ToolHandler> { ["lookup"] = tool }, source.Token));

            AssertCancelled(_spans.Root);
            Assert.Empty(_spans.Open);
            Assert.Single(fake.Events(Error));
            Assert.Empty(fake.Events(Success));
            Assert.Equal(2.0, Assert.Single(fake.Events(TokensTotal)).Metric);
        }

        [Fact]
        public async Task SecondTurnFailureCarriesTheErrorTypeAndStatusAndSendsTheFirstTurnsTokens()
        {
            var fake = UseConfigWithTool();
            var error = new RateLimitException(429);
            Chat.ThenToolCall("lookup").ThenThrow(error);

            var thrown = await Assert.ThrowsAsync<RateLimitException>(() =>
                InvokeAsync(new Dictionary<string, ToolHandler> { ["lookup"] = Tool() }));

            Assert.Same(error, thrown);
            var failedChat = _spans.Named("chat ").Last();
            foreach (var span in new[] { _spans.Root, failedChat })
            {
                Assert.Equal(ActivityStatusCode.Error, span.Status);
                Assert.Equal(nameof(RateLimitException), span.AttrString("error.type"));
                Assert.Equal(429, span.Attr("http.response.status_code"));
                Assert.Null(span.Attr("launchdarkly.run.cancelled"));
            }

            Assert.Single(fake.Events(Error));
            Assert.Empty(fake.Events(Success));
            Assert.Equal(2.0, Assert.Single(fake.Events(TokensTotal)).Metric);
            Assert.Equal(1L, Convert.ToInt64(_spans.Root.Attr("gen_ai.usage.input_tokens")));
        }

        [Fact]
        public async Task FailureBeforeAnyUsageCarriesTheErrorTypeAndSendsNoTokens()
        {
            var fake = UseConfigWithTool();
            Chat.ThenThrow(new InvalidOperationException("provider down"));

            await Assert.ThrowsAsync<InvalidOperationException>(() => InvokeAsync());

            Assert.Equal(nameof(InvalidOperationException), _spans.Root.AttrString("error.type"));
            Assert.Equal(nameof(InvalidOperationException), _spans.Named("chat ").Single().AttrString("error.type"));
            Assert.Null(_spans.Root.Attr("http.response.status_code"));
            Assert.Single(fake.Events(Error));
            Assert.Empty(fake.EventsStartingWith("$ld:ai:tokens:"));
        }

        [Fact]
        public async Task SpentTokensFollowTheErrorAndDurationAndFoldTheCache()
        {
            var fake = UseConfigWithTool();
            Chat.Then(_ => new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                new List<AIContent> { new FunctionCallContent("call-1", "lookup", new Dictionary<string, object?>()) }))
            {
                Usage = new UsageDetails { InputTokenCount = 10, CachedInputTokenCount = 4, OutputTokenCount = 2 },
            }).ThenThrow(new InvalidOperationException("provider down"));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                InvokeAsync(new Dictionary<string, ToolHandler> { ["lookup"] = Tool() }));

            var runEvents = new HashSet<string> { Duration, Success, Error, TokensTotal, TokensInput, TokensOutput };
            Assert.Equal(
                new[] { Duration, Error, TokensTotal, TokensInput, TokensOutput },
                fake.Tracks.Select(t => t.Name).Where(runEvents.Contains).ToArray());
            Assert.Equal(10.0, Assert.Single(fake.Events(TokensInput)).Metric);
            Assert.Equal(2.0, Assert.Single(fake.Events(TokensOutput)).Metric);
            Assert.Equal(12.0, Assert.Single(fake.Events(TokensTotal)).Metric);
        }

        [Fact]
        public async Task AToolThatFailsOnItsOwnIsAToolErrorAndTheRunSendsItsSpentTokens()
        {
            var fake = UseConfigWithTool();
            Chat.ThenToolCall("lookup").ThenText("never");
            var failing = new FunctionTool((_, _) => throw new InvalidOperationException("lookup failed"));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                InvokeAsync(new Dictionary<string, ToolHandler> { ["lookup"] = failing }));

            var tool = _spans.Single("execute_tool lookup");
            Assert.Equal("tool_error", tool.AttrString("error.type"));
            Assert.Null(tool.Attr("launchdarkly.run.cancelled"));
            Assert.Equal(nameof(InvalidOperationException), _spans.Root.AttrString("error.type"));
            Assert.Single(fake.Events(Error));
            Assert.Equal(2.0, Assert.Single(fake.Events(TokensTotal)).Metric);
        }

        [Fact]
        public async Task AToolErrorWithAStatusCarriesIt()
        {
            UseConfigWithTool();
            Chat.ThenToolCall("lookup").ThenText("never");
            var failing = new FunctionTool((_, _) => throw new RateLimitException(503));

            await Assert.ThrowsAsync<RateLimitException>(() =>
                InvokeAsync(new Dictionary<string, ToolHandler> { ["lookup"] = failing }));

            var tool = _spans.Single("execute_tool lookup");
            Assert.Equal("tool_error", tool.AttrString("error.type"));
            Assert.Equal(503, tool.Attr("http.response.status_code"));
        }

        [Fact]
        public async Task ADirectlyCalledHandlerThatIsCancelledLabelsItsSpansAndSendsNoEvents()
        {
            var fake = UseFakeClient();
            fake.ClearTracks();
            using var source = new CancellationTokenSource();
            Chat.ThenToolCall("lookup").ThenText("never");
            var handler = Handler();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handler.InvokeAsync(
                new HandlerRequest(Config() with { Tools = ConfigTools("lookup") })
                {
                    UserInput = "hi",
                    ToolHandlers = new Dictionary<string, ToolHandler> { ["lookup"] = CancellingTool(source) },
                },
                source.Token));

            AssertCancelled(_spans.Single("execute_tool lookup"));
            AssertCancelled(_spans.Root);
            Assert.Empty(_spans.Open);
            Assert.Empty(fake.EventsStartingWith("$ld:ai:generation:"));
            Assert.Empty(fake.EventsStartingWith("$ld:ai:tokens:"));
            Assert.Empty(fake.Events(Duration));
        }

        [Fact]
        public async Task ACancellationTheChatClientWrapsKeepsItsOwnType()
        {
            UseConfigWithTool();
            Chat.ThenThrow(new TaskCanceledException("timed out"));

            await Assert.ThrowsAsync<TaskCanceledException>(() => InvokeAsync());

            AssertCancelled(_spans.Root);
        }

        /// <summary>A provider error with an HTTP status, as an SDK's exception carries one.</summary>
        private sealed class RateLimitException : Exception
        {
            public RateLimitException(int statusCode)
                : base("rate limited")
            {
                StatusCode = statusCode;
            }

            public int StatusCode { get; }
        }
    }
}
