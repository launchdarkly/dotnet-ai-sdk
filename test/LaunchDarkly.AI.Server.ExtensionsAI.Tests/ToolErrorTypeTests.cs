using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using LaunchDarkly.AI.TestHelpers;
using Xunit;

namespace LaunchDarkly.AI.Server.ExtensionsAI.Tests
{
    /// <summary>
    /// A tool span that ends in error carries <c>error.type</c> <c>tool_error</c> and no result; a
    /// tool span that ends OK carries no <c>error.type</c>, and one ended by cancellation carries
    /// <c>cancelled</c> instead of <c>tool_error</c>.
    /// </summary>
    public sealed class ToolErrorTypeTests : HandlerHarness, IDisposable
    {
        private readonly SpanRecorder _spans = new SpanRecorder();

        public void Dispose() => _spans.Dispose();

        [Fact]
        public async Task FailingToolSpanHasToolErrorTypeAndNoResult()
        {
            Chat.ThenToolCall("ok", callId: "c1").ThenToolCall("bad", callId: "c2").ThenText("never");
            var handler = Handler(new ChatClientHandlerOptions { CaptureContent = true });
            var failing = new FunctionTool((_, _) => throw new InvalidOperationException("lookup failed"));

            await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
                Config() with { Tools = ConfigTools("ok", "bad") },
                tools: new Dictionary<string, ToolHandler> { ["ok"] = Tool(result: "fine"), ["bad"] = failing },
                handler: handler));

            var ok = _spans.Single("execute_tool ok");
            Assert.Equal(ActivityStatusCode.Ok, ok.Status);
            Assert.Null(ok.Attr("error.type"));
            Assert.Equal("fine", ok.AttrString("gen_ai.tool.call.result"));

            var bad = _spans.Single("execute_tool bad");
            Assert.Equal(ActivityStatusCode.Error, bad.Status);
            Assert.Equal("tool_error", bad.AttrString("error.type"));
            Assert.Null(bad.Attr("gen_ai.tool.call.result"));
            Assert.NotNull(bad.Event("exception"));
        }

        [Fact]
        public async Task OnlyTheToolSpanGetsTheToolErrorType()
        {
            Chat.ThenToolCall("bad").ThenText("never");
            var failing = new FunctionTool((_, _) => throw new InvalidOperationException("lookup failed"));

            await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
                Config() with { Tools = ConfigTools("bad") },
                tools: new Dictionary<string, ToolHandler> { ["bad"] = failing }));

            Assert.Equal("tool_error", _spans.Single("execute_tool bad").AttrString("error.type"));
            Assert.Equal(nameof(InvalidOperationException), _spans.Root.AttrString("error.type"));
            Assert.All(_spans.Named("chat "), s => Assert.Null(s.Attr("error.type")));
        }

        [Fact]
        public async Task CancelledToolSpanIsCancelledNotAToolError()
        {
            Chat.ThenToolCall("slow").ThenText("never");
            var cancelled = new FunctionTool((_, _) => throw new OperationCanceledException("cancelled"));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(
                Config() with { Tools = ConfigTools("slow") },
                tools: new Dictionary<string, ToolHandler> { ["slow"] = cancelled }));

            var span = _spans.Single("execute_tool slow");
            Assert.Equal(ActivityStatusCode.Error, span.Status);
            Assert.NotNull(span.Event("exception"));
            Assert.Equal("cancelled", span.AttrString("error.type"));
            Assert.Equal(true, span.Attr("launchdarkly.run.cancelled"));
        }
    }
}
