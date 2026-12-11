using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LaunchDarkly.AI.Server.ExtensionsAI.Internal;
using LaunchDarkly.AI.TestHelpers;
using Microsoft.Extensions.AI;
using Xunit;

namespace LaunchDarkly.AI.Server.ExtensionsAI.Tests
{
    /// <summary>
    /// The caller's current activity survives a run: the tool loop clears it for its own body, and
    /// the caller's activity is current again once the run returns or throws.
    /// </summary>
    public sealed class CallerActivityTests : HandlerHarness, IDisposable
    {
        private readonly SpanRecorder _spans = new SpanRecorder();

        public void Dispose() => _spans.Dispose();

        [Fact]
        public async Task CallersActivityIsCurrentAfterAToolLoopRun()
        {
            Chat.ThenToolCall("a").ThenText("done");
            using var caller = new Activity("caller").Start();

            await RunAsync(Config() with { Tools = ConfigTools("a") }, tools: new Dictionary<string, ToolHandler> { ["a"] = Tool() });

            Assert.Same(caller, Activity.Current);
        }

        [Fact]
        public async Task CallersActivityIsCurrentAfterAToolLoopRunThatThrows()
        {
            Chat.ThenToolCall("a").ThenText("never");
            var failing = new FunctionTool((_, _) => throw new InvalidOperationException("tool failed"));
            using var caller = new Activity("caller").Start();

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RunAsync(Config() with { Tools = ConfigTools("a") }, tools: new Dictionary<string, ToolHandler> { ["a"] = failing }));

            Assert.Same(caller, Activity.Current);
        }

        [Fact]
        public async Task LoopRestoresTheCurrentActivityAfterItReturns()
        {
            using var caller = new Activity("caller").Start();
            var request = new ToolLoopRequest(
                new List<ChatMessage> { new ChatMessage(ChatRole.User, "hi") },
                new ChatOptions(),
                (_, _, _) => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"))),
                (_, _) => throw new InvalidOperationException("no tool call expected"));

            await FunctionInvokingToolLoop.Instance.RunAsync(request, CancellationToken.None);

            Assert.Same(caller, Activity.Current);
        }

        [Fact]
        public async Task LoopRestoresTheCurrentActivityAfterItThrows()
        {
            using var caller = new Activity("caller").Start();
            Activity? duringTurn = caller;
            var request = new ToolLoopRequest(
                new List<ChatMessage> { new ChatMessage(ChatRole.User, "hi") },
                new ChatOptions(),
                (_, _, _) =>
                {
                    duringTurn = Activity.Current;
                    throw new InvalidOperationException("model failed");
                },
                (_, _) => throw new InvalidOperationException("no tool call expected"));

            // Started here, not inside the assertion's own async lambda, so a change the loop makes to
            // this context before its first await is still visible below.
            var run = FunctionInvokingToolLoop.Instance.RunAsync(request, CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => run);

            Assert.Null(duringTurn);
            Assert.Same(caller, Activity.Current);
        }
    }
}
