using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using LaunchDarkly.AI.TestHelpers;
using LaunchDarkly.Logging;
using LaunchDarkly.Sdk;
using Xunit;

namespace LaunchDarkly.AI.Server.Tests
{
    /// <summary>
    /// Code-defined prompts in the core package: <see cref="LdAi.ResolvePromptAsync"/> and
    /// <see cref="ResolvedPrompt.TrackAsync{T}"/>, one test per row of the behavior table, plus drift,
    /// tracking, content capture and the never-mutate and never-raise rules.
    /// </summary>
    public class ResolvePromptTests : LdAiTestBase
    {
        private const string CodeText = "Be helpful.";
        private const string Linked = "v1";

        private static readonly Dictionary<string, JsonElement> _codeParameters = new Dictionary<string, JsonElement>
        {
            ["temperature"] = Fixtures.Json("0.1"),
            ["seed"] = Fixtures.Json("7"),
        };

        private static ResolvePromptArgs Args(Prompt? prompt = null, string linked = Linked, bool? capture = null, IReadOnlyDictionary<string, object?>? variables = null) => new ResolvePromptArgs
        {
            Key = Fixtures.ConfigKey,
            Context = Fixtures.UserContext,
            LinkedVariation = linked,
            Prompt = prompt ?? new Prompt(CodeText),
            Model = "code-model",
            Provider = "OpenAI",
            Parameters = _codeParameters,
            Variables = variables,
            CaptureContent = capture,
        };

        // The fixture variation is "v1" at version 2, model test-model, provider OpenAI, instructions "Be helpful.".
        private static FakeLdClient Serve(Action<JsonObject>? edit = null)
        {
            var fake = UseFakeClient();
            fake.Variations[Fixtures.ConfigKey] = Fixtures.EnabledConfig(edit: edit);
            return fake;
        }

        private static Task<string> Call() => Task.FromResult("answer");

        private static TrackedOutput Describe(string text) => new TrackedOutput
        {
            Text = text,
            Usage = new TokenUsage { Input = 3, Output = 4 },
        };

        private IReadOnlyList<string> Logged(LogLevel level) =>
            Logs.GetMessages().Where(m => m.Level == level).Select(m => m.Text).ToList();

        private static IReadOnlyList<TrackedEvent> AiEvents(FakeLdClient fake) =>
            fake.Tracks.Where(t => t.Name.StartsWith("$ld:ai:", StringComparison.Ordinal) && t.Name != "$ld:ai:sdk:usage" && t.Name != "$ld:ai:sdk:info").ToList();

        // ---- The linked variation ----

        [Fact]
        public async Task LinkedVariation_ReturnsTheCodesValuesAndTracksUnderIt()
        {
            var fake = Serve(j => j["model"] = new JsonObject { ["name"] = "code-model" });
            var args = Args();
            using var spans = new SpanRecorder();

            var resolved = await LdAi.ResolvePromptAsync(args);

            Assert.Equal(ResolvedSource.Linked, resolved.Source);
            Assert.Equal("v1", resolved.VariationKey);
            Assert.Same(args.Prompt, resolved.Prompt);
            Assert.Equal("code-model", resolved.Model);
            Assert.Equal("OpenAI", resolved.Provider);
            Assert.Same(_codeParameters, resolved.Parameters);

            var answer = await resolved.TrackAsync(_ => Call(), Describe);

            Assert.Equal("answer", answer);
            var success = Assert.Single(fake.Events("$ld:ai:generation:success"));
            Assert.Equal("v1", success.DataString("variationKey"));
            Assert.Equal(2, success.DataJson.GetProperty("version").GetInt32());
            Assert.Single(fake.Events("$ld:ai:duration:total"));
            Assert.Equal(7.0, Assert.Single(fake.Events("$ld:ai:tokens:total")).Metric);
            Assert.Equal(3.0, Assert.Single(fake.Events("$ld:ai:tokens:input")).Metric);
            Assert.Equal(4.0, Assert.Single(fake.Events("$ld:ai:tokens:output")).Metric);
            Assert.Null(spans.Root.Attr("launchdarkly.code.drift"));
            Assert.DoesNotContain(Logged(LogLevel.Info), m => m.Contains("differs"));
        }

        [Fact]
        public async Task LinkedVariation_WithDifferentServedContent_StillRunsTheCodeAndMarksDrift()
        {
            Serve(j => j["instructions"] = "LaunchDarkly's older prompt.");
            var args = Args();
            using var spans = new SpanRecorder();

            var resolved = await LdAi.ResolvePromptAsync(args);
            await resolved.TrackAsync(_ => Call());
            await (await LdAi.ResolvePromptAsync(args)).TrackAsync(_ => Call());

            Assert.Equal(ResolvedSource.Linked, resolved.Source);
            Assert.Same(args.Prompt, resolved.Prompt);
            Assert.All(spans.Named("invoke_agent"), root => Assert.Equal(true, root.Attr("launchdarkly.code.drift")));
            Assert.Single(Logged(LogLevel.Info), m => m.Contains("differs from variation \"v1\" (version 2)"));
        }

        [Fact]
        public async Task LinkedVariation_IgnoresTrailingWhitespaceForDrift()
        {
            Serve(j =>
            {
                j["instructions"] = CodeText + "  \n";
                j["model"] = new JsonObject { ["name"] = "code-model" };
            });
            using var spans = new SpanRecorder();

            await (await LdAi.ResolvePromptAsync(Args())).TrackAsync(_ => Call());

            Assert.Null(spans.Root.Attr("launchdarkly.code.drift"));
        }

        [Fact]
        public async Task LinkedVariation_WithADifferentModel_MarksDrift()
        {
            Serve();
            using var spans = new SpanRecorder();

            await (await LdAi.ResolvePromptAsync(Args())).TrackAsync(_ => Call());

            Assert.Equal(true, spans.Root.Attr("launchdarkly.code.drift"));
        }

        [Fact]
        public async Task LinkedVariation_IsNotRendered()
        {
            Serve(j => j["instructions"] = "Hi {{name}}");
            var code = new Prompt("Hi {{name}}");

            var resolved = await LdAi.ResolvePromptAsync(Args(code, variables: new Dictionary<string, object?> { ["name"] = "Ada" }));

            Assert.Equal("Hi {{name}}", resolved.Prompt.Text);
        }

        [Fact]
        public async Task AKeyThatDiffersOnlyByCase_IsAnotherVariation()
        {
            Serve();

            var resolved = await LdAi.ResolvePromptAsync(Args(linked: "V1"));

            Assert.Equal(ResolvedSource.Variation, resolved.Source);
        }

        // ---- Who owns the linked variation (_ldMeta.managedInCode) ----

        private static void Owned(JsonObject j, JsonNode? managedInCode)
        {
            j["_ldMeta"]!["managedInCode"] = managedInCode;
            j["instructions"] = "LaunchDarkly's prompt for {{name}}.";
            j["model"] = new JsonObject { ["name"] = "served-model" };
        }

        public static TheoryData<string> CodeOwnedValues() => new TheoryData<string>
        {
            "true", "absent", "\"false\"", "0", "null",
        };

        [Theory]
        [MemberData(nameof(CodeOwnedValues))]
        public async Task LinkedVariation_IsCodeOwnedUnlessManagedInCodeIsFalse(string value)
        {
            Serve(j =>
            {
                Owned(j, null);
                var meta = (JsonObject)j["_ldMeta"]!;
                meta.Remove("managedInCode");
                if (value != "absent")
                {
                    meta["managedInCode"] = JsonNode.Parse(value);
                }
            });
            var args = Args();

            var resolved = await LdAi.ResolvePromptAsync(args);

            Assert.Equal(ResolvedSource.Linked, resolved.Source);
            Assert.Same(args.Prompt, resolved.Prompt);
            Assert.Equal("code-model", resolved.Model);
        }

        [Fact]
        public async Task ManagedInCode_IsParsedOnlyWhenItIsABoolean()
        {
            Serve(j => j["_ldMeta"]!["managedInCode"] = false);
            Assert.False((await LdAi.InspectConfigAsync(Fixtures.ConfigKey, Fixtures.UserContext)).Meta!.ManagedInCode);
            Serve(j => j["_ldMeta"]!["managedInCode"] = "false");
            Assert.Null((await LdAi.InspectConfigAsync(Fixtures.ConfigKey, Fixtures.UserContext)).Meta!.ManagedInCode);
            Serve();
            Assert.Null((await LdAi.InspectConfigAsync(Fixtures.ConfigKey, Fixtures.UserContext)).Meta!.ManagedInCode);
        }

        [Fact]
        public async Task LinkedVariationOwnedByLaunchDarkly_ReturnsItsMappedContent_TrackedUnderIt()
        {
            var fake = Serve(j => Owned(j, false));
            var args = Args(variables: new Dictionary<string, object?> { ["name"] = "Ada" });
            using var spans = new SpanRecorder();

            var resolved = await LdAi.ResolvePromptAsync(args);
            await resolved.TrackAsync(_ => Call());
            await LdAi.ResolvePromptAsync(args);

            Assert.Equal(ResolvedSource.Variation, resolved.Source);
            Assert.Equal("v1", resolved.VariationKey);
            Assert.Equal("LaunchDarkly's prompt for Ada.", resolved.Prompt.Text);
            Assert.Equal("served-model", resolved.Model);
            Assert.Equal(CodeText, args.Prompt!.Text);
            var success = Assert.Single(fake.Events("$ld:ai:generation:success"));
            Assert.Equal("v1", success.DataString("variationKey"));
            Assert.Equal(2, success.DataJson.GetProperty("version").GetInt32());
            Assert.Null(spans.Root.Attr("launchdarkly.code.drift"));
            Assert.Single(Logged(LogLevel.Info), m => m.Contains("owned by LaunchDarkly"));
            Assert.DoesNotContain(Logged(LogLevel.Info), m => m.Contains("differs"));
        }

        [Fact]
        public async Task LinkedVariationOwnedByLaunchDarkly_WithClassifiersOnly_KeepsTheCodesPrompt()
        {
            var fake = Serve(j =>
            {
                j["_ldMeta"]!["managedInCode"] = false;
                j.Remove("instructions");
                j["classifiers"] = new JsonArray { new JsonObject { ["name"] = "c" } };
            });
            var args = Args();

            var resolved = await LdAi.ResolvePromptAsync(args);
            await resolved.TrackAsync(_ => Call());

            Assert.Equal(ResolvedSource.Variation, resolved.Source);
            Assert.Same(args.Prompt, resolved.Prompt);
            Assert.Equal("test-model", resolved.Model);
            Assert.Single(fake.Events("$ld:ai:generation:success"));
            Assert.DoesNotContain(Logged(LogLevel.Warn), m => m.Contains("cannot run"));
        }

        [Fact]
        public async Task OwnershipIsReadOnEveryEvaluation()
        {
            var fake = Serve(j => Owned(j, true));
            var args = Args(variables: new Dictionary<string, object?> { ["name"] = "Ada" });

            var first = await LdAi.ResolvePromptAsync(args);
            fake.Variations[Fixtures.ConfigKey] = Fixtures.EnabledConfig(edit: j => Owned(j, false));
            var second = await LdAi.ResolvePromptAsync(args);

            Assert.Equal(ResolvedSource.Linked, first.Source);
            Assert.Same(args.Prompt, first.Prompt);
            Assert.Equal(ResolvedSource.Variation, second.Source);
            Assert.Equal("LaunchDarkly's prompt for Ada.", second.Prompt.Text);
            Assert.Single(Logged(LogLevel.Info), m => m.Contains("owned by LaunchDarkly"));
        }

        [Fact]
        public async Task ANonLinkedVariationMarkedCodeOwned_IsStillAnotherVariation()
        {
            Serve(j =>
            {
                Owned(j, true);
                j["_ldMeta"]!["variationKey"] = "other-file";
            });

            var resolved = await LdAi.ResolvePromptAsync(Args());

            Assert.Equal(ResolvedSource.Variation, resolved.Source);
            Assert.Equal("served-model", resolved.Model);
        }

        // ---- Another variation ----

        [Fact]
        public async Task AnotherVariation_ReturnsItsRenderedPromptModelAndMergedParameters()
        {
            var fake = Serve(j =>
            {
                j["_ldMeta"]!["variationKey"] = "candidate";
                j["instructions"] = "Answer {{name}}, user {{ldContext.key}}.";
                j["model"] = new JsonObject
                {
                    ["name"] = "served-model",
                    ["parameters"] = new JsonObject { ["temperature"] = 0.9, ["top_p"] = 0.5 },
                };
            });
            var args = Args(variables: new Dictionary<string, object?> { ["name"] = "Ada" });

            var resolved = await LdAi.ResolvePromptAsync(args);

            Assert.Equal(ResolvedSource.Variation, resolved.Source);
            Assert.Equal("candidate", resolved.VariationKey);
            Assert.Equal("Answer Ada, user user-123.", resolved.Prompt.Text);
            Assert.Null(resolved.Prompt.Messages);
            Assert.Equal("served-model", resolved.Model);
            Assert.Equal("OpenAI", resolved.Provider);
            Assert.Equal(0.9, resolved.Parameters["temperature"].GetDouble());
            Assert.Equal(0.5, resolved.Parameters["top_p"].GetDouble());
            Assert.Equal(7, resolved.Parameters["seed"].GetInt32());
            Assert.Equal(0.1, _codeParameters["temperature"].GetDouble());

            await resolved.TrackAsync(_ => Call());
            Assert.Equal("candidate", Assert.Single(fake.Events("$ld:ai:generation:success")).DataString("variationKey"));
            Assert.Empty(Logged(LogLevel.Warn));
        }

        [Fact]
        public async Task AnotherVariation_WithMessages_IsJoinedIntoTheCodesInstructionString()
        {
            Serve(j =>
            {
                j["_ldMeta"]!["variationKey"] = "candidate";
                j.Remove("instructions");
                j["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = "One." },
                    new JsonObject { ["role"] = "user", ["content"] = "Dropped." },
                    new JsonObject { ["role"] = "system", ["content"] = "Two." },
                };
            });

            var first = await LdAi.ResolvePromptAsync(Args());
            await LdAi.ResolvePromptAsync(Args());

            Assert.Equal("One.\nTwo.", first.Prompt.Text);
            Assert.Single(Logged(LogLevel.Warn), m => m.Contains("non-system messages"));
        }

        [Fact]
        public async Task AnotherVariation_WithInstructions_BecomesOneSystemMessageForAMessageListPrompt()
        {
            Serve(j => j["_ldMeta"]!["variationKey"] = "candidate");
            var code = new Prompt(new List<ConfigMessage> { new ConfigMessage(MessageRoles.System, "Code."), new ConfigMessage(MessageRoles.User, "Hi") });

            var resolved = await LdAi.ResolvePromptAsync(Args(code));

            var message = Assert.Single(resolved.Prompt.Messages!);
            Assert.Equal(MessageRoles.System, message.Role);
            Assert.Equal(CodeText, message.Content);
            Assert.Equal(2, code.Messages!.Count);
        }

        [Theory]
        [InlineData("classifiers-only")]
        [InlineData("empty-instructions")]
        public async Task AnotherVariationWithNoPrompt_KeepsTheCodesPrompt_AndAppliesItsModel(string shape)
        {
            var fake = Serve(j =>
            {
                j["_ldMeta"]!["variationKey"] = "candidate";
                j["model"] = new JsonObject
                {
                    ["name"] = "served-model",
                    ["parameters"] = new JsonObject { ["temperature"] = 0.9 },
                };
                if (shape == "classifiers-only")
                {
                    j.Remove("instructions");
                    j["classifiers"] = new JsonArray { new JsonObject { ["name"] = "c" } };
                }
                else
                {
                    j["instructions"] = "";
                }
            });
            var textArgs = Args();
            var messageArgs = Args(new Prompt(new List<ConfigMessage>
            {
                new ConfigMessage(MessageRoles.System, CodeText),
                new ConfigMessage(MessageRoles.User, "Hello {{name}}"),
            }));

            var text = await LdAi.ResolvePromptAsync(textArgs);
            var messages = await LdAi.ResolvePromptAsync(messageArgs);
            await text.TrackAsync(_ => Call());

            Assert.Equal(ResolvedSource.Variation, text.Source);
            Assert.Equal("candidate", text.VariationKey);
            Assert.Same(textArgs.Prompt, text.Prompt);
            Assert.Same(messageArgs.Prompt, messages.Prompt);
            Assert.Equal("served-model", text.Model);
            Assert.Equal("OpenAI", text.Provider);
            Assert.Equal(0.9, text.Parameters["temperature"].GetDouble());
            Assert.Equal(7, text.Parameters["seed"].GetInt32());
            Assert.Equal("candidate", Assert.Single(fake.Events("$ld:ai:generation:success")).DataString("variationKey"));
            Assert.DoesNotContain(Logged(LogLevel.Warn), m => m.Contains("cannot run"));
        }

        [Fact]
        public async Task AnotherVariationWithEmptyInstructionsButMessages_RunsItsMessages()
        {
            Serve(j =>
            {
                j["_ldMeta"]!["variationKey"] = "candidate";
                j["instructions"] = "";
                j["messages"] = new JsonArray
                {
                    new JsonObject { ["role"] = "system", ["content"] = "Served for {{name}}." },
                    new JsonObject { ["role"] = "user", ["content"] = "Served turn." },
                };
            });
            var variables = new Dictionary<string, object?> { ["name"] = "Ada" };

            var text = await LdAi.ResolvePromptAsync(Args(variables: variables));
            var messages = await LdAi.ResolvePromptAsync(Args(
                new Prompt(new List<ConfigMessage> { new ConfigMessage(MessageRoles.System, CodeText) }),
                variables: variables));

            Assert.Equal(ResolvedSource.Variation, text.Source);
            Assert.Equal("Served for Ada.", text.Prompt.Text);
            Assert.Equal(
                new[] { (MessageRoles.System, "Served for Ada."), (MessageRoles.User, "Served turn.") },
                messages.Prompt.Messages!.Select(m => (m.Role, m.Content)).ToArray());
        }

        // ---- Fallback rows ----

        public static TheoryData<string, LogLevel> FallbackRows() => new TheoryData<string, LogLevel>
        {
            { "disabled", LogLevel.Info },
            { "missing", LogLevel.Warn },
            { "invalid", LogLevel.Warn },
            { "unreachable", LogLevel.Warn },
            { "not-initialized", LogLevel.Warn },
            { "client-throws", LogLevel.Warn },
        };

        private FakeLdClient? Arrange(string row)
        {
            switch (row)
            {
                case "disabled":
                    return Serve(j => j["_ldMeta"]!["enabled"] = false);
                case "missing":
                    return UseFakeClient();
                case "invalid":
                    return Serve(j => j.Remove("model"));
                case "unreachable":
                    // No client and no LD_SDK_KEY: initialization fails.
                    return null;
                case "not-initialized":
                    var fake = Serve();
                    fake.IsInitialized = false;
                    return fake;
                default:
                    var throwing = Serve();
                    throwing.VariationException = new InvalidOperationException("boom");
                    return throwing;
            }
        }

        [Theory]
        [MemberData(nameof(FallbackRows))]
        public async Task FallbackRow_ReturnsTheCodesOwnValues_TracksNothing_AndLogsOnce(string row, LogLevel level)
        {
            var fake = Arrange(row);
            var args = Args();
            using var spans = new SpanRecorder();

            var resolved = await LdAi.ResolvePromptAsync(args);
            var again = await LdAi.ResolvePromptAsync(args);
            var answer = await resolved.TrackAsync(_ => Call(), Describe);

            Assert.Equal(ResolvedSource.Fallback, resolved.Source);
            Assert.Null(resolved.VariationKey);
            Assert.Same(args.Prompt, resolved.Prompt);
            Assert.Equal("code-model", resolved.Model);
            Assert.Equal("OpenAI", resolved.Provider);
            Assert.Same(_codeParameters, resolved.Parameters);
            Assert.Equal(ResolvedSource.Fallback, again.Source);
            Assert.Equal("answer", answer);
            if (fake != null)
            {
                Assert.Empty(AiEvents(fake));
            }

            Assert.Empty(spans.Finished);
            Assert.Single(Logged(level), m => m.Contains(Fixtures.ConfigKey));
        }

        [Fact]
        public async Task FallbackRow_TrackAsyncPassesTheCallsErrorThrough()
        {
            var fake = UseFakeClient();
            var resolved = await LdAi.ResolvePromptAsync(Args());

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                resolved.TrackAsync<string>(_ => throw new InvalidOperationException("provider down")));

            Assert.Equal("provider down", error.Message);
            Assert.Empty(AiEvents(fake));
        }

        // ---- Programming errors ----

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        public async Task AnEmptyLinkedVariationThrows(string? linked)
        {
            Serve();
            await Assert.ThrowsAsync<ArgumentException>(() => LdAi.ResolvePromptAsync(Args(linked: linked!)));
        }

        [Fact]
        public async Task AnEmptyKeyOrNoPromptThrows()
        {
            Serve();
            await Assert.ThrowsAsync<ArgumentException>(() => LdAi.ResolvePromptAsync(new ResolvePromptArgs { LinkedVariation = Linked, Prompt = new Prompt("x") }));
            await Assert.ThrowsAsync<ArgumentException>(() => LdAi.ResolvePromptAsync(new ResolvePromptArgs { Key = Fixtures.ConfigKey, LinkedVariation = Linked }));
            await Assert.ThrowsAsync<ArgumentNullException>(() => LdAi.ResolvePromptAsync(null!));
        }

        // ---- Tracking ----

        [Fact]
        public async Task ARun_IsOneInvokeAgentWithOneChatSpan_AndOneRunIdAcrossItsEvents()
        {
            var fake = Serve(j => j["_ldMeta"]!["variationKey"] = "candidate");
            using var spans = new SpanRecorder();

            var resolved = await LdAi.ResolvePromptAsync(Args());
            await resolved.TrackAsync(_ => Call(), Describe, input: "question");

            var root = spans.Root;
            var chat = spans.Single("chat test-model");
            Assert.Equal(root.SpanId, chat.ParentSpanId);
            Assert.Empty(spans.Open);
            var runIds = AiEvents(fake).Select(e => e.DataString("runId")).Distinct().ToList();
            Assert.Equal(root.AttrString("launchdarkly.run.id"), Assert.Single(runIds));
            Assert.Equal(Fixtures.ConfigKey, root.AttrString("launchdarkly.config.key"));
            Assert.Equal("candidate", root.AttrString("launchdarkly.variation.key"));
            Assert.NotNull(root.Event("feature_flag"));
            Assert.Equal(3L, chat.Attr("gen_ai.usage.input_tokens"));
            Assert.Equal(4L, root.Attr("gen_ai.usage.output_tokens"));
        }

        [Fact]
        public async Task TwoRunsOfOneResolvedPrompt_HaveTwoRunIds()
        {
            var fake = Serve();
            var resolved = await LdAi.ResolvePromptAsync(Args());

            await resolved.TrackAsync(_ => Call());
            await resolved.TrackAsync(_ => Call());

            var runIds = fake.Events("$ld:ai:generation:success").Select(e => e.DataString("runId")).ToList();
            Assert.Equal(2, runIds.Distinct().Count());
            Assert.Single(fake.Evaluations);
        }

        [Fact]
        public async Task AFailedCall_TracksAnErrorAndRethrows()
        {
            var fake = Serve();
            using var spans = new SpanRecorder();
            var resolved = await LdAi.ResolvePromptAsync(Args());

            await Assert.ThrowsAsync<TimeoutException>(() => resolved.TrackAsync<string>(_ => throw new TimeoutException()));

            Assert.Single(fake.Events("$ld:ai:generation:error"));
            Assert.Single(fake.Events("$ld:ai:duration:total"));
            Assert.Empty(fake.Events("$ld:ai:generation:success"));
            Assert.Equal(System.Diagnostics.ActivityStatusCode.Error, spans.Root.Status);
            Assert.Empty(spans.Open);
        }

        [Fact]
        public async Task AFailedCall_LabelsItsSpansWithTheErrorTypeAndStatus_AndSendsNoTokens()
        {
            var fake = Serve();
            using var spans = new SpanRecorder();
            var resolved = await LdAi.ResolvePromptAsync(Args());

            await Assert.ThrowsAsync<RateLimitError>(() => resolved.TrackAsync<string>(_ => throw new RateLimitError()));

            Assert.Equal(
                new[] { "$ld:ai:duration:total", "$ld:ai:generation:error" },
                AiEvents(fake).Select(e => e.Name).ToArray());
            foreach (var span in new[] { spans.Root, spans.Single("chat code-model") })
            {
                Assert.Equal(System.Diagnostics.ActivityStatusCode.Error, span.Status);
                Assert.Equal("RateLimitError", span.AttrString("error.type"));
                Assert.Equal(429, span.Attr("http.response.status_code"));
                Assert.Null(span.Attr("launchdarkly.run.cancelled"));
            }
        }

        [Fact]
        public async Task AFailedCall_ReadsTheStatusFromAnInnerException()
        {
            Serve();
            using var spans = new SpanRecorder();
            var resolved = await LdAi.ResolvePromptAsync(Args());

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                resolved.TrackAsync<string>(_ => throw new InvalidOperationException("wrapped", new RateLimitError())));

            Assert.Equal("InvalidOperationException", spans.Root.AttrString("error.type"));
            Assert.Equal(429, spans.Root.Attr("http.response.status_code"));
        }

        [Fact]
        public async Task ACancelledCall_IsAFailedRun_MarkedCancelledOnEverySpan()
        {
            var fake = Serve();
            using var spans = new SpanRecorder();
            using var cancel = new System.Threading.CancellationTokenSource();
            var resolved = await LdAi.ResolvePromptAsync(Args());

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolved.TrackAsync<string>(
                token =>
                {
                    cancel.Cancel();
                    token.ThrowIfCancellationRequested();
                    return Call();
                },
                Describe,
                cancellationToken: cancel.Token));

            Assert.Single(fake.Events("$ld:ai:generation:error"));
            Assert.Single(fake.Events("$ld:ai:duration:total"));
            Assert.Empty(fake.Events("$ld:ai:generation:success"));
            Assert.Empty(fake.Events("$ld:ai:tokens:total"));
            foreach (var span in new[] { spans.Root, spans.Single("chat code-model") })
            {
                Assert.Equal(System.Diagnostics.ActivityStatusCode.Error, span.Status);
                Assert.Equal("cancelled", span.AttrString("error.type"));
                Assert.Equal(true, span.Attr("launchdarkly.run.cancelled"));
            }

            Assert.Empty(spans.Open);
        }

        [Theory]
        [InlineData(Linked)]
        [InlineData("other-linked")]
        public async Task ARun_CarriesTheEnvironmentIdOfItsEvaluation(string linked)
        {
            var fake = Serve();
            fake.Hooks.Add(new LaunchDarkly.AI.Server.Internal.EnvironmentIdHook());
            fake.EnvironmentId = "env-123";
            using var spans = new SpanRecorder();

            await (await LdAi.ResolvePromptAsync(Args(linked: linked))).TrackAsync(_ => Call(), Describe);

            Assert.Equal("env-123", spans.Root.AttrString("launchdarkly.environment.id"));
            Assert.Equal("env-123", spans.Root.Event("feature_flag")!.Value.EventAttr("feature_flag.set.id"));
            Assert.Null(Assert.Single(spans.Named("chat ")).Attr("launchdarkly.environment.id"));
            Assert.All(AiEvents(fake), t => Assert.False(t.HasData("environmentId")));
        }

        [Fact]
        public async Task ARunWithoutTheHook_HasNoEnvironmentId()
        {
            var fake = Serve();
            fake.EnvironmentId = "env-123";
            using var spans = new SpanRecorder();

            await (await LdAi.ResolvePromptAsync(Args())).TrackAsync(_ => Call());

            Assert.Null(spans.Root.Attr("launchdarkly.environment.id"));
        }

        [Theory]
        [InlineData(Linked)]
        [InlineData("other-linked")]
        public async Task WithoutAProvider_GenAiSystemIsTheVariationsProvider_LikeGenAiProviderName(string linked)
        {
            Serve(j => j["provider"] = new JsonObject { ["name"] = "Anthropic" });
            using var spans = new SpanRecorder();
            var args = new ResolvePromptArgs
            {
                Key = Fixtures.ConfigKey,
                Context = Fixtures.UserContext,
                LinkedVariation = linked,
                Prompt = new Prompt(CodeText),
            };

            await (await LdAi.ResolvePromptAsync(args)).TrackAsync(_ => Call());

            foreach (var span in new[] { spans.Root, Assert.Single(spans.Named("chat ")) })
            {
                Assert.Equal("anthropic", span.AttrString("gen_ai.provider.name"));
                Assert.Equal("anthropic", span.AttrString("gen_ai.system"));
            }
        }

        [Fact]
        public async Task ARunWithoutDescribe_TracksNoTokens_AndLogsThatOnceAtDebug()
        {
            var fake = Serve();
            var resolved = await LdAi.ResolvePromptAsync(Args());

            await resolved.TrackAsync(_ => Call());
            await resolved.TrackAsync(_ => Call());
            await resolved.TrackAsync(_ => Call(), Describe);

            Assert.Equal(3, fake.Events("$ld:ai:generation:success").Count);
            Assert.Single(fake.Events("$ld:ai:tokens:total"));
            Assert.Single(Logged(LogLevel.Debug), m => m.Contains("describe") && m.Contains(Fixtures.ConfigKey));
        }

        [Fact]
        public async Task TrackingThatThrows_NeverFailsTheRun()
        {
            var fake = Serve();
            fake.TrackThrows = true;
            var resolved = await LdAi.ResolvePromptAsync(Args());

            Assert.Equal("answer", await resolved.TrackAsync(_ => Call(), _ => throw new InvalidOperationException("bad reader")));
            await Assert.ThrowsAsync<TimeoutException>(() => resolved.TrackAsync<string>(_ => throw new TimeoutException()));
        }

        [Fact]
        public async Task AJudgeConfiguration_WarnsThatJudgesDoNotRunYet()
        {
            Serve(j => j["judgeConfiguration"] = new JsonObject { ["judges"] = new JsonArray() });

            await (await LdAi.ResolvePromptAsync(Args())).TrackAsync(_ => Call());

            Assert.Single(Logged(LogLevel.Warn), m => m.Contains("does not run judges yet"));
        }

        // ---- Content capture ----

        [Theory]
        [InlineData(true, true, true)]
        [InlineData(false, true, false)]
        [InlineData(null, true, true)]
        [InlineData(null, false, false)]
        [InlineData(true, false, true)]
        public async Task ContentCapture_FollowsTheCallThenTheDefault(bool? call, bool processDefault, bool expected)
        {
            LdAi.Configure(new SdkOptions { CaptureContent = processDefault });
            Serve();
            using var spans = new SpanRecorder();

            await (await LdAi.ResolvePromptAsync(Args(capture: call))).TrackAsync(_ => Call(), Describe, input: "question");

            var chat = spans.Single("chat code-model");
            Assert.Equal(expected, chat.Attr("gen_ai.prompt.0.content") != null);
            Assert.Equal(expected, chat.Attr("gen_ai.completion.0.content") != null);
            var flagValue = spans.Root.Event("feature_flag")!.Value.EventAttr("feature_flag.result.value") as string;
            Assert.Equal(expected, flagValue!.StartsWith("{", StringComparison.Ordinal));
            Assert.NotNull(chat.Attr("gen_ai.usage.input_tokens"));
        }
    }

    /// <summary>A provider error that carries an HTTP status, as the OpenAI and Azure SDKs' errors do.</summary>
    internal sealed class RateLimitError : Exception
    {
        public RateLimitError()
            : base("rate limited")
        {
        }

        public int Status => 429;
    }
}
