using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LaunchDarkly.AI.TestHelpers;
using Xunit;

namespace LaunchDarkly.AI.Server.ExtensionsAI.Tests
{
    /// <summary>
    /// A tool is offered to the model under its config key, which is also the key of its tool
    /// handler, and a tool call is routed by that key. The tool's <c>name</c> field does not change
    /// what the model sees or which handler runs, as in the other LaunchDarkly AI SDKs.
    /// </summary>
    public sealed class ToolKeyNamingTests : HandlerHarness, IDisposable
    {
        private readonly SpanRecorder _spans = new SpanRecorder();

        public void Dispose() => _spans.Dispose();

        private static IReadOnlyDictionary<string, ToolDefinition> Named(params (string Key, string Name)[] tools) =>
            tools.ToDictionary(t => t.Key, t => Fixtures.Tool(t.Key, "does " + t.Key) with { Name = t.Name });

        [Fact]
        public async Task ToolIsOfferedAndRoutedByItsKeyWhenItsNameDiffers()
        {
            var ran = new List<string>();
            Chat.ThenToolCall("lookup").ThenText("done");

            var result = await RunAsync(Config() with { Tools = Named(("lookup", "search_docs")) },
                tools: new Dictionary<string, ToolHandler> { ["lookup"] = Tool(ran, name: "lookup") });

            Assert.Equal(new[] { "lookup" }, Chat.Requests[0].ToolNames);
            Assert.Equal(new[] { "lookup" }, ran);
            Assert.Equal("done", result.Output);
            Assert.Equal("lookup", _spans.Single("execute_tool lookup").AttrString("gen_ai.tool.name"));
        }

        [Fact]
        public async Task CallByTheNameFieldFailsClosed()
        {
            var ran = new List<string>();
            Chat.ThenToolCall("search_docs").ThenText("never");

            var ex = await Assert.ThrowsAsync<LdAiException>(() => RunAsync(Config() with { Tools = Named(("lookup", "search_docs")) },
                tools: new Dictionary<string, ToolHandler> { ["lookup"] = Tool(ran, name: "lookup") }));

            Assert.Contains("search_docs", ex.Message, StringComparison.Ordinal);
            Assert.Empty(ran);
        }

        [Fact]
        public async Task TwoKeysWithTheSameNameAreBothOfferedUnderTheirKeys()
        {
            var ran = new List<string>();
            Chat.ThenToolCall("b").ThenText("done");

            await RunAsync(Config() with { Tools = Named(("a", "shared"), ("b", "shared")) },
                tools: new Dictionary<string, ToolHandler> { ["a"] = Tool(ran, name: "a"), ["b"] = Tool(ran, name: "b") });

            Assert.Equal(new[] { "a", "b" }, Chat.Requests[0].ToolNames.OrderBy(n => n, StringComparer.Ordinal));
            Assert.Equal(new[] { "b" }, ran);
        }

        [Fact]
        public async Task NameEqualToAnotherKeyDoesNotChangeRouting()
        {
            var ran = new List<string>();
            Chat.ThenToolCall("a").ThenToolCall("b").ThenText("done");

            await RunAsync(Config() with { Tools = Named(("a", "b"), ("b", "a")) },
                tools: new Dictionary<string, ToolHandler> { ["a"] = Tool(ran, name: "a"), ["b"] = Tool(ran, name: "b") });

            Assert.Equal(new[] { "a", "b" }, Chat.Requests[0].ToolNames.OrderBy(n => n, StringComparer.Ordinal));
            Assert.Equal(new[] { "a", "b" }, ran);
        }
    }
}
