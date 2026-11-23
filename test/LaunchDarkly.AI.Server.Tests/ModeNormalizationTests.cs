using System.Threading.Tasks;
using LaunchDarkly.AI.TestHelpers;
using Xunit;

namespace LaunchDarkly.AI.Server.Tests
{
    /// <summary>
    /// A variation's mode string selects one of the two handler modes.
    /// </summary>
    public class ModeNormalizationTests : InvokeHarness
    {
        private async Task<string> SelectedModeFor(string? mode)
        {
            SetVariation(mode: mode);
            var config = LdAi.Config(new ConfigArgs
            {
                Key = Fixtures.ConfigKey,
                Handlers = new[]
                {
                    Fixtures.RecordingHandler("OpenAI", HandlerModes.Agent, "agent"),
                    Fixtures.RecordingHandler("OpenAI", HandlerModes.Messages, "messages"),
                },
            });
            return (string)(await config.InvokeAsync("hi", Fixtures.UserContext)).Response!;
        }

        [Theory]
        [InlineData("agent", "agent")]
        [InlineData("messages", "messages")]
        [InlineData("completion", "messages")]
        [InlineData("judge", "messages")]
        [InlineData("something-new", "messages")]
        [InlineData(null, "messages")]
        public async Task ModeSelectsTheHandlerMode(string? variationMode, string expected) =>
            Assert.Equal(expected, await SelectedModeFor(variationMode));

        // A handler's own mode is normalized the same way, for selection as for registry identity:
        // a handler that names "completion" serves messages mode.
        [Fact]
        public async Task HandlerModeIsNormalizedForSelection()
        {
            SetVariation(mode: "messages");
            var config = LdAi.Config(new ConfigArgs
            {
                Key = Fixtures.ConfigKey,
                Handlers = new[] { Fixtures.RecordingHandler("OpenAI", "completion", "completion-handler") },
            });
            Assert.Equal("completion-handler", (await config.InvokeAsync("hi", Fixtures.UserContext)).Response);
        }

        [Fact]
        public async Task HandlerThatReplacedAnotherInTheRegistryIsSelected()
        {
            SetVariation(mode: "messages");
            var registry = new Registry();
            registry.Register(new[] { Fixtures.RecordingHandler("OpenAI", HandlerModes.Messages, "first") });
            registry.Register(new[] { Fixtures.RecordingHandler("OpenAI", "completion", "second") });
            var config = LdAi.Config(new ConfigArgs { Key = Fixtures.ConfigKey, Registry = registry });
            Assert.Equal("second", (await config.InvokeAsync("hi", Fixtures.UserContext)).Response);
        }
    }
}
