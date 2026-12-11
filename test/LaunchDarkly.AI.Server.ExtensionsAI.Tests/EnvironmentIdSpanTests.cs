using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using LaunchDarkly.AI.TestHelpers;
using Xunit;

namespace LaunchDarkly.AI.Server.ExtensionsAI.Tests
{
    /// <summary>
    /// The environment ID on the root span (<c>launchdarkly.environment.id</c>) and on its
    /// <c>feature_flag</c> event (<c>feature_flag.set.id</c>): the same value, both omitted when the
    /// ID is unknown, and never on the child spans.
    /// </summary>
    public sealed class EnvironmentIdSpanTests : HandlerHarness, IDisposable
    {
        private readonly SpanRecorder _spans = new SpanRecorder();

        public void Dispose() => _spans.Dispose();

        private Task RunWithToolAsync(string? environmentId)
        {
            Chat.ThenToolCall("lookup").ThenText("done");
            var vars = new Dictionary<string, object?> { ["__ld"] = Fixtures.LdFixture() with { EnvironmentId = environmentId } };
            return RunAsync(Config() with { Tools = ConfigTools("lookup") }, variables: vars,
                tools: new Dictionary<string, ToolHandler> { ["lookup"] = Tool() });
        }

        [Fact]
        public async Task RootAndItsEventCarryTheSameEnvironmentId()
        {
            await RunWithToolAsync("env-123");

            var root = _spans.Root;
            Assert.Equal("env-123", root.AttrString("launchdarkly.environment.id"));
            Assert.Equal("env-123", root.Event("feature_flag")!.Value.EventAttr("feature_flag.set.id"));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public async Task BothAreOmittedWhenTheEnvironmentIdIsUnknown(string? environmentId)
        {
            await RunWithToolAsync(environmentId);

            var root = _spans.Root;
            Assert.Null(root.Attr("launchdarkly.environment.id"));
            var flagEvent = root.Event("feature_flag");
            Assert.NotNull(flagEvent);
            Assert.Null(flagEvent!.Value.EventAttr("feature_flag.set.id"));
        }

        [Fact]
        public async Task ChildSpansDoNotCarryTheEnvironmentId()
        {
            await RunWithToolAsync("env-123");

            Assert.NotEmpty(_spans.Named("chat "));
            Assert.All(_spans.Named("chat "), s => Assert.Null(s.Attr("launchdarkly.environment.id")));
            Assert.Null(_spans.Single("execute_tool lookup").Attr("launchdarkly.environment.id"));
        }
    }
}
