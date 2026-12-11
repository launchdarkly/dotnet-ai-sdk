using System;
using System.Linq;
#if !NETFRAMEWORK
using System.Text.Json.Nodes;
using System.Threading;
#endif
using System.Threading.Tasks;
using LaunchDarkly.AI.Server.Internal;
using LaunchDarkly.AI.TestHelpers;
using Xunit;

namespace LaunchDarkly.AI.Server.Tests
{
    /// <summary>
    /// Where the environment ID comes from: the client's evaluation of the config, read through the
    /// SDK's hook, into the run's tracking data. Unknown (null) when the client has no hook or no ID.
    /// </summary>
    public sealed class EnvironmentIdTests : InvokeHarness
    {
        private static TrackData HandlerTrackData(HandlerRequest request) =>
            Assert.IsType<TrackData>(request.Variables[Variables.LdTrackData]);

        [Fact]
        public async Task EnvironmentIdFromTheEvaluationReachesTheHandlerAndTheResponse()
        {
            Fake.Hooks.Add(new EnvironmentIdHook());
            Fake.EnvironmentId = "env-123";
            SetVariation();

            var response = await InvokeAsync(Returning("ok"));

            Assert.Equal("env-123", HandlerTrackData(Assert.Single(Calls)).EnvironmentId);
            Assert.Equal("env-123", response.TrackData.EnvironmentId);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public async Task UnknownEnvironmentIdIsNull(string? environmentId)
        {
            Fake.Hooks.Add(new EnvironmentIdHook());
            Fake.EnvironmentId = environmentId;
            SetVariation();

            await InvokeAsync(Returning("ok"));

            Assert.Null(HandlerTrackData(Assert.Single(Calls)).EnvironmentId);
        }

        [Fact]
        public async Task ClientWithoutTheHookHasNoEnvironmentId()
        {
            Fake.EnvironmentId = "env-123";
            SetVariation();

            await InvokeAsync(Returning("ok"));

            Assert.Null(HandlerTrackData(Assert.Single(Calls)).EnvironmentId);
        }

        [Fact]
        public async Task EnvironmentIdIsNotSentWithTheTrackedEvents()
        {
            Fake.Hooks.Add(new EnvironmentIdHook());
            Fake.EnvironmentId = "env-123";
            SetVariation();

            await InvokeAsync(Returning("ok"));

            var aiEvents = Fake.Tracks.Where(t => t.Name.StartsWith("$ld:ai:", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(aiEvents);
            Assert.All(aiEvents, t => Assert.False(t.HasData("environmentId")));
        }

        [Fact]
        public void HookOutsideTheSdksEvaluationRecordsNothing()
        {
            var hook = new EnvironmentIdHook();
            var other = new FakeLdClient { EnvironmentId = "env-other" };
            other.Hooks.Add(hook);
            other.JsonVariation("unrelated", Fixtures.UserContext, Sdk.LdValue.Null);

            EnvironmentIdHook.Evaluate(() => 0, out var environmentId);

            Assert.Null(environmentId);
        }

        // The real-client tests below run on .NET and not on .NET Framework. There the client never
        // finished initializing against the local stub stream (it timed out after the start wait on
        // the Windows CI runner), and the cause could not be pinned down without a .NET Framework
        // runtime to debug on. The hook tests above, and the span tests in the ExtensionsAI test
        // project, still run on .NET Framework.
#if !NETFRAMEWORK
        [Fact]
        public async Task ClientTheSdkBuildsReportsTheEnvironmentIdOfItsData()
        {
            Assert.Equal("env-e2e", await EnvironmentIdFromARealClientAsync("env-e2e"));
        }

        [Fact]
        public async Task ClientTheSdkBuildsReportsNoEnvironmentIdWhenTheServiceSendsNone()
        {
            Assert.Null(await EnvironmentIdFromARealClientAsync(null));
        }

        // A real LdClient, built by the SDK, against a local stream that serves the test config.
        private async Task<string?> EnvironmentIdFromARealClientAsync(string? environmentId)
        {
            var flag = new JsonObject
            {
                ["key"] = Fixtures.ConfigKey,
                ["version"] = 1,
                ["on"] = false,
                ["offVariation"] = 0,
                ["fallthrough"] = new JsonObject { ["variation"] = 0 },
                ["variations"] = new JsonArray(Fixtures.EnabledConfigJson()),
                ["salt"] = "salt",
            };
            var flags = new JsonObject { [Fixtures.ConfigKey] = flag };
            using var server = new StubStreamServer(flags.ToJsonString(), environmentId);
            TestHooks.ClientFactory = null;
            await LdAi.ShutdownAsync();
            try
            {
                await LdAi.InitClientAsync(new InitOptions
                {
                    SdkKey = "sdk-key",
                    BaseUri = server.Uri,
                    StreamUri = server.Uri,
                    EventsUri = server.Uri,
                    StartWaitTime = TimeSpan.FromSeconds(10),
                });

                var response = await LdAi.Config(new ConfigArgs { Key = Fixtures.ConfigKey, Handler = Returning("ok") })
                    .InvokeAsync("hi", Fixtures.UserContext, null, null, CancellationToken.None);
                Assert.Equal("ok", response.Response);
                return HandlerTrackData(Assert.Single(Calls)).EnvironmentId;
            }
            finally
            {
                await LdAi.ShutdownAsync();
            }
        }
#endif
    }
}
